// File: TwitchService.cs
//
// Copyright (c) Captolamia
// This file is part of CAP Chat Interactive (RICS).
// Licensed under the GNU Affero General Public License v3.0 or later.
// See LICENSE.txt in the project root for full license text.
//
// Service to manage Twitch chat connection and messaging

/*
 * IMPLEMENTATION NOTES:
 * - Twitch role hierarchy dictated by platform API requirements
 * - Karma systems are standard industry practice (non-protectable)
 * - Virtual currency management follows functional necessities
 * - All platform-specific structures follow external constraints
 */

using CAP_ChatInteractive.Incidents;
using CAP_ChatInteractive.Utilities;
using CAP_ChatInteractive.Windows;
using RimWorld;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TwitchLib.Api;
using TwitchLib.Client;
using TwitchLib.Client.Events;
using TwitchLib.Client.Models;
using TwitchLib.Communication.Clients;
using TwitchLib.Communication.Events;
using TwitchLib.Communication.Models;
using UnityEngine;
using Verse;


namespace CAP_ChatInteractive
{
    public class TwitchService
    {
        private readonly StreamServiceSettings _settings;
        private TwitchClient _client;
        private DateTime _lastMessageTime = DateTime.MinValue;
        private readonly TimeSpan _messageDelay = TimeSpan.FromMilliseconds(100);
        private bool _isConnecting = false;
        private CancellationTokenSource _connectionTimeoutToken;

        // One TwitchClient is live. A generation marks that attempt so a timed-out
        // connect cannot join late and sit beside the next client.
        private readonly object _connectionLock = new object();
        private int _connectionGeneration;
        private bool _disconnectRequested;
        private int _reconnectInProgress;
        private int _reconnectEpoch;
        private int _reconnectFailures;
        private int _attemptLost;
        private DateTime _ignoreDisconnectUntil = DateTime.MinValue;
        private DateTime _nextReconnectUtc = DateTime.MinValue;
        private int _clientInstanceId;
        private readonly Dictionary<TwitchClient, int> _clientIds = new Dictionary<TwitchClient, int>();
        private readonly Dictionary<TwitchClient, int> _clientGenerations = new Dictionary<TwitchClient, int>();

        // TwitchLib can deliver the same IRC line twice after its own reconnect.
        private readonly object _seenMessageLock = new object();
        private readonly Dictionary<string, DateTime> _seenMessageIds = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        private const int SeenMessageIdCap = 500;
        private static readonly TimeSpan SeenMessageIdWindow = TimeSpan.FromMinutes(2);
        private static readonly TimeSpan DisconnectDebounce = TimeSpan.FromSeconds(2);
        private DateTime _lastWhisperReminderTime = DateTime.MinValue;
        private TwitchAPI _helixApi;
        private readonly Dictionary<string, string> _userIdCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // === Twitch Raids Feature ===
        private readonly Dictionary<string, DateTime> _recentRaiders = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private DateTime _lastRaidTriggerTime = DateTime.MinValue;
        private const int RaidDebounceSeconds = 30; // prevent duplicate raid triggers (global) or per-raider notifs

        // === Twitch Raids Feature - Join System ===
        // Supports multiple simultaneous raids by merging into one collection window + combined raid
        // Twitch IRC OnUserJoined (JOIN) is often late or missing; chat auto-add is the reliable fallback.
        private readonly List<string> _raidJoinList = new List<string>(30);
        private bool _raidJoinWindowActive = false;
        private DateTime _raidJoinStartTime = DateTime.MinValue;
        private string _primaryRaiderName = null;
        // Diagnostic counters for end-of-window summary (reset when a new window opens)
        private int _raidJoinCountFromIrc;
        private int _raidJoinCountFromChat;
        private int _raidJoinCountFromCommand;

        /// <summary>
        /// Public read-only view of whether a raid join window is currently active.
        /// Used by GameComponentTick to avoid polling UpdateRaidJoinTimer() on every throttled tick
        /// when no raid has occurred (eliminates the main source of stutter when the feature is enabled but idle).
        /// </summary>
        public bool IsRaidJoinWindowActive => _raidJoinWindowActive;

        /// <summary>
        /// Configured join-collection window in seconds (default 240). Twitch can delay JOIN ~2+ min.
        /// Clamped 60–360 so bad saves cannot break the feature.
        /// </summary>
        private int GetRaidJoinWindowSeconds()
        {
            int seconds = CAPChatInteractiveMod.Instance?.Settings?.GlobalSettings?.TwitchRaidJoinWindowSeconds ?? 240;
            return Mathf.Clamp(seconds, 60, 360);
        }

        public bool IsConnected => _client?.IsConnected == true;

        /// <summary>True while a connect attempt is in progress. The disconnect alert stays hidden until this clears.</summary>
        public bool IsConnecting => _isConnecting;

        // Events for other parts of your mod to subscribe to
        public event Action<string, string> OnWhisperReceived; // username, message 1.0.17
        public event Action<string, string> OnMessageReceived; // username, message
        public event Action<string> OnConnected;
        public event Action<string> OnDisconnected;

        public TwitchService(StreamServiceSettings settings)
        {
            // Logger.Debug($"TwitchService constructor called with settings: {settings != null}");
            _settings = settings;

            if (_settings != null)
            {
                Logger.Debug($"TwitchService - BotUsername: {_settings.BotUsername}, Channel: {_settings.ChannelName}, TokenLength: {_settings.AccessToken?.Length ?? 0}");
            }
        }

        /// <summary>User or startup connect. Stops any in-flight auto-reconnect first.</summary>
        public void Connect()
        {
            CancelReconnect();
            lock (_connectionLock)
            {
                _disconnectRequested = false;
            }

            ConnectCore();
        }

        /// <summary>
        /// Opens one new client. Returns false when this call did not start an attempt
        /// (already connected, missing credentials, or a newer attempt won the lock).
        /// </summary>
        private bool ConnectCore()
        {
            TwitchClient previous = null;
            int generation;
            CancellationToken timeoutToken;

            lock (_connectionLock)
            {
                if (_isConnecting)
                {
                    Logger.Debug("Already connecting - skipping duplicate request");
                    return false;
                }

                if (IsConnected)
                {
                    Logger.Debug("Already connected - skipping");
                    return false;
                }

                if (_settings == null || !_settings.CanConnect)
                {
                    Logger.Error("Cannot connect to Twitch: Missing credentials or settings null");
                    return false;
                }

                _attemptLost = 0;
                generation = ++_connectionGeneration;
                _isConnecting = true;

                _connectionTimeoutToken?.Cancel();
                _connectionTimeoutToken = new CancellationTokenSource();
                timeoutToken = _connectionTimeoutToken.Token;

                previous = _client;
                _client = null;
            }

            Logger.Twitch($"Attempting to connect to Twitch... gen={generation}");

            if (previous != null)
                DropClientInstance(previous, "replaced");

            int generationCaptured = generation;
            Task.Delay(15000, timeoutToken).ContinueWith(t => HandleConnectTimeout(t, generationCaptured));

            try
            {
                return InitializeClient(generation);
            }
            catch (Exception ex)
            {
                Logger.Error($"Failed to start Twitch connection: {ex.Message}");
                TwitchClient failed = null;
                lock (_connectionLock)
                {
                    if (generation == _connectionGeneration)
                    {
                        failed = _client;
                        _client = null;
                        if (_settings != null)
                            _settings.IsConnected = false;
                        _isConnecting = false;
                        _connectionTimeoutToken?.Cancel();
                        _connectionGeneration++;
                    }
                }

                if (failed != null)
                    DropClientInstance(failed, "connect-failed");
                return false;
            }
        }

        /// <summary>
        /// User disconnect. Sets the flag before the client is dropped so a library
        /// disconnect event does not start a reconnect.
        /// </summary>
        public void Disconnect()
        {
            TwitchClient client = null;
            int clientId = 0;
            try
            {
                lock (_connectionLock)
                {
                    _disconnectRequested = true;
                    _connectionGeneration++;
                    _isConnecting = false;
                    _connectionTimeoutToken?.Cancel();
                    _connectionTimeoutToken = null;
                    client = _client;
                    _client = null;
                    if (_settings != null)
                        _settings.IsConnected = false;
                    else
                        Logger.Warning("Disconnect called with null _settings");
                }

                CancelReconnect();
                clientId = ClientId(client);
                if (client != null)
                    DropClientInstance(client, "user");

                try
                {
                    OnDisconnected?.Invoke(_settings?.ChannelName ?? "Unknown");
                }
                catch (Exception invokeEx)
                {
                    Logger.Warning($"Twitch disconnect listeners failed: {invokeEx.Message}");
                }

                Logger.Twitch($"Disconnected from Twitch (clean shutdown) client={clientId}");
            }
            catch (Exception ex)
            {
                Logger.Error($"Error disconnecting from Twitch: {ex.Message}");
                if (_settings != null)
                    _settings.IsConnected = false;
            }
        }

        private bool InitializeClient(int generation)
        {
            string formattedToken = CleanOAuthToken(_settings.AccessToken);
            var credentials = new ConnectionCredentials(_settings.BotUsername, formattedToken);

            var clientOptions = new ClientOptions
            {
                MessagesAllowedInPeriod = 100,
                ThrottlingPeriod = TimeSpan.FromSeconds(30),
                // null skips only the immediate policy reconnect in Communication 1.0.6.
                // StartMonitorTask still calls _Reconnect when NotConnectedCounter hits
                // 25, 75, 150, 300, or 600+ (about 5s, 15s, 30s, 60s, 120s). That
                // watchdog cannot be turned off. Dedup and Reconnect() cover it.
                ReconnectionPolicy = null,
                DisconnectWait = 1000
            };

            var socket = new WebSocketClient(clientOptions);
            var client = new TwitchClient(socket);
            int clientId = RegisterClient(client, generation);

            lock (_connectionLock)
            {
                if (generation != _connectionGeneration || _disconnectRequested)
                {
                    // A newer Connect or Disconnect won. Do not keep this socket.
                }
                else
                {
                    _client = client;
                }
            }

            if (!ReferenceEquals(_client, client))
            {
                lock (_connectionLock)
                {
                    if (generation != _connectionGeneration && _client == null)
                        _isConnecting = false;
                }

                DropClientInstance(client, "superseded");
                return false;
            }

            client.Initialize(credentials, _settings.ChannelName?.ToLowerInvariant());
            InitializeHelixApi(formattedToken);
            SubscribeToEvents(client);

            Logger.Twitch($"Twitch connect starting client={clientId} gen={generation}");
            client.Connect();
            return true;
        }

        private void HandleConnectTimeout(Task task, int generation)
        {
            if (task.IsCanceled)
                return;

            TwitchClient doomed = null;
            bool liveAttempt = false;
            lock (_connectionLock)
            {
                if (generation != _connectionGeneration)
                {
                    doomed = FindClientByGeneration(generation);
                    if (doomed == null || ReferenceEquals(doomed, _client))
                        return;
                }
                else if (!_isConnecting || _client?.IsConnected == true)
                {
                    return;
                }
                else
                {
                    doomed = _client;
                    _client = null;
                    _isConnecting = false;
                    _connectionGeneration++;
                    if (_settings != null)
                        _settings.IsConnected = false;
                    liveAttempt = true;
                }
            }

            if (doomed == null)
                return;

            if (!liveAttempt)
            {
                Logger.Twitch($"Ignoring timed-out connect gen={generation} client={ClientId(doomed)}");
                DropClientInstance(doomed, "abandoned-timeout");
                return;
            }

            Logger.Error("Twitch connection timeout after 15s");
            DropClientInstance(doomed, "timeout");
            try
            {
                OnDisconnected?.Invoke(_settings?.ChannelName ?? "Unknown");
            }
            catch (Exception invokeEx)
            {
                Logger.Warning($"Twitch disconnect listeners failed: {invokeEx.Message}");
            }
        }

        private void InitializeHelixApi(string accessToken)
        {
            if (string.IsNullOrEmpty(_settings.ClientId))
            {
                Logger.Warning("No ClientId set — whispers will fallback to public chat (add in Twitch tab)");
                return;
            }

            _helixApi = new TwitchAPI();
            _helixApi.Settings.ClientId = _settings.ClientId;
            _helixApi.Settings.AccessToken = accessToken.Replace("oauth:", "");
            Logger.Debug("Helix API ready for private whispers");
        }

        private string CleanOAuthToken(string token)
        {
            if (string.IsNullOrEmpty(token))
                return token;

            // Remove any whitespace
            token = token.Trim();

            // Ensure it starts with oauth:
            if (!token.StartsWith("oauth:"))
            {
                token = "oauth:" + token;
            }

            // Remove any extra characters that might have been copied
            if (token.Contains(" "))
            {
                token = token.Split(' ')[0]; // Take first part only
            }

            // Logger.Debug($"Cleaned token to: {token.Substring(0, Math.Min(15, token.Length))}...");
            return token;
        }

        private void SubscribeToEvents(TwitchClient client)
        {
            if (client == null)
                return;

            try
            {
                client.OnConnected += OnClientConnected;
                client.OnJoinedChannel += OnJoinedChannel;
                client.OnMessageReceived += OnChatMessageReceived;
                client.OnWhisperReceived += OnWhisperMessageReceived;
                client.OnConnectionError += OnConnectionError;
                client.OnDisconnected += OnClientDisconnected;
                client.OnError += OnClientError;
                client.OnIncorrectLogin += OnIncorrectLogin;
                client.OnUserJoined += OnUserJoined;
                client.OnUserLeft += OnUserLeft;
                client.OnRaidNotification += OnRaidNotificationReceived;

                Logger.Twitch($"Twitch events subscribed client={ClientId(client)}");
            }
            catch (Exception ex)
            {
                Logger.Error($"Failed to subscribe to Twitch events: {ex.Message}");
            }
        }

        private void SafeUnsubscribeFromEvents(TwitchClient client)
        {
            if (client == null)
                return;

            try
            {
                client.OnConnected -= OnClientConnected;
                client.OnJoinedChannel -= OnJoinedChannel;
                client.OnMessageReceived -= OnChatMessageReceived;
                client.OnWhisperReceived -= OnWhisperMessageReceived;
                client.OnConnectionError -= OnConnectionError;
                client.OnDisconnected -= OnClientDisconnected;
                client.OnError -= OnClientError;
                client.OnIncorrectLogin -= OnIncorrectLogin;
                client.OnUserJoined -= OnUserJoined;
                client.OnUserLeft -= OnUserLeft;
                client.OnRaidNotification -= OnRaidNotificationReceived;

                Logger.Twitch($"Twitch events unsubscribed client={ClientId(client)}");
            }
            catch (Exception ex)
            {
                Logger.Warning($"SafeUnsubscribe partial failure client={ClientId(client)}: {ex.Message}");
            }
        }

        private int RegisterClient(TwitchClient client, int generation)
        {
            int id = Interlocked.Increment(ref _clientInstanceId);
            lock (_connectionLock)
            {
                _clientIds[client] = id;
                _clientGenerations[client] = generation;
            }
            return id;
        }

        private int ClientId(TwitchClient client)
        {
            if (client == null)
                return 0;
            lock (_connectionLock)
            {
                return _clientIds.TryGetValue(client, out int id) ? id : 0;
            }
        }

        private TwitchClient FindClientByGeneration(int generation)
        {
            foreach (KeyValuePair<TwitchClient, int> pair in _clientGenerations)
            {
                if (pair.Value == generation)
                    return pair.Key;
            }
            return null;
        }

        private void ForgetClient(TwitchClient client)
        {
            if (client == null)
                return;
            lock (_connectionLock)
            {
                _clientIds.Remove(client);
                _clientGenerations.Remove(client);
            }
        }

        /// <summary>Unsubscribe and close one instance. Safe to call more than once.</summary>
        private void DropClientInstance(TwitchClient client, string reason)
        {
            if (client == null)
                return;

            int id = ClientId(client);
            SafeUnsubscribeFromEvents(client);
            try
            {
                client.Disconnect();
            }
            catch (Exception ex)
            {
                Logger.Warning($"Twitch client={id} disconnect ({reason}): {ex.Message}");
            }

            ForgetClient(client);
            Logger.Twitch($"Dropped Twitch client={id} ({reason})");
        }

        private void QueueDrop(TwitchClient client, string reason)
        {
            if (client == null)
                return;
            Task.Run(() => DropClientInstance(client, reason));
        }

        private bool IsCurrentAttempt(object sender)
        {
            var client = sender as TwitchClient;
            if (client == null)
                return false;
            lock (_connectionLock)
            {
                if (!ReferenceEquals(client, _client))
                    return false;
                return _clientGenerations.TryGetValue(client, out int generation)
                    && generation == _connectionGeneration;
            }
        }

        /// <summary>
        /// Late connect or join from a client this service already replaced.
        /// Queued so we do not call Disconnect from inside TwitchLib's Close.
        /// </summary>
        private void IgnoreAbandoned(object sender, string what)
        {
            var client = sender as TwitchClient;
            Logger.Twitch($"Ignoring late Twitch {what} client={ClientId(client)}");
            if (client == null)
                return;

            lock (_connectionLock)
            {
                if (ReferenceEquals(_client, client))
                {
                    _client = null;
                    _isConnecting = false;
                    if (_settings != null)
                        _settings.IsConnected = false;
                }
            }

            QueueDrop(client, "abandoned-" + what);
        }

        private void CancelReconnect()
        {
            Interlocked.Increment(ref _reconnectEpoch);
            Interlocked.Exchange(ref _reconnectInProgress, 0);
        }

        private static TimeSpan ReconnectDelay(int failures)
        {
            if (failures <= 0)
                return TimeSpan.FromSeconds(1);
            if (failures == 1)
                return TimeSpan.FromSeconds(2);
            if (failures == 2)
                return TimeSpan.FromSeconds(4);
            if (failures == 3)
                return TimeSpan.FromSeconds(8);
            return TimeSpan.FromSeconds(30);
        }

        private bool ShouldDropDuplicate(string id, string kind)
        {
            if (string.IsNullOrEmpty(id))
                return false;

            string key = kind + ":" + id;
            DateTime now = DateTime.UtcNow;
            lock (_seenMessageLock)
            {
                if (_seenMessageIds.ContainsKey(key))
                {
                    Logger.Warning($"Dropped duplicate Twitch {kind} id={id}");
                    return true;
                }

                _seenMessageIds[key] = now;
                PruneSeenMessages(now);
            }

            return false;
        }

        private void PruneSeenMessages(DateTime now)
        {
            if (_seenMessageIds.Count == 0)
                return;

            List<string> remove = null;
            foreach (KeyValuePair<string, DateTime> pair in _seenMessageIds)
            {
                if (now - pair.Value <= SeenMessageIdWindow)
                    continue;
                if (remove == null)
                    remove = new List<string>();
                remove.Add(pair.Key);
            }

            if (remove != null)
            {
                for (int i = 0; i < remove.Count; i++)
                    _seenMessageIds.Remove(remove[i]);
            }

            while (_seenMessageIds.Count > SeenMessageIdCap)
            {
                string oldestKey = null;
                DateTime oldest = DateTime.MaxValue;
                foreach (KeyValuePair<string, DateTime> pair in _seenMessageIds)
                {
                    if (pair.Value < oldest)
                    {
                        oldest = pair.Value;
                        oldestKey = pair.Key;
                    }
                }

                if (oldestKey == null)
                    break;
                _seenMessageIds.Remove(oldestKey);
            }
        }

        private void BeginReconnect(TwitchClient orphan)
        {
            if (Interlocked.CompareExchange(ref _reconnectInProgress, 1, 0) != 0)
            {
                _attemptLost = 1;
                Logger.Twitch($"Twitch disconnect during reconnect client={ClientId(orphan)}");
                return;
            }

            _attemptLost = 0;
            int epoch = Volatile.Read(ref _reconnectEpoch);
            Task.Run(() => ReconnectWorker(epoch, orphan));
        }

        /// <summary>
        /// One reconnect at a time. Waits out TwitchLib's in-flight Open, closes that
        /// client, then connects a new one. Backs off when the new attempt fails.
        /// </summary>
        private void ReconnectWorker(int epoch, TwitchClient orphan)
        {
            bool retryAfterFailure = false;
            try
            {
                if (orphan != null)
                {
                    TwitchClient ghost = orphan;
                    Task.Delay(12000).ContinueWith(t =>
                    {
                        if (!ReferenceEquals(ghost, _client))
                            DropClientInstance(ghost, "ghost");
                    });
                }

                while (epoch == Volatile.Read(ref _reconnectEpoch) && !_disconnectRequested)
                {
                    TimeSpan delay = ReconnectDelay(_reconnectFailures);
                    DateTime notBefore = _nextReconnectUtc;
                    DateTime now = DateTime.UtcNow;
                    if (notBefore > now)
                    {
                        TimeSpan extra = notBefore - now;
                        if (extra > delay)
                            delay = extra;
                    }

                    if (delay > TimeSpan.Zero)
                        Thread.Sleep(delay);

                    if (epoch != Volatile.Read(ref _reconnectEpoch) || _disconnectRequested)
                        return;
                    if (_settings == null || !_settings.CanConnect)
                        return;

                    if (orphan != null)
                    {
                        lock (_connectionLock)
                        {
                            if (ReferenceEquals(_client, orphan))
                            {
                                _client = null;
                                _isConnecting = false;
                            }
                        }

                        DropClientInstance(orphan, "reconnect");
                        orphan = null;
                    }

                    if (epoch != Volatile.Read(ref _reconnectEpoch) || _disconnectRequested)
                        return;

                    _attemptLost = 0;
                    int generation;
                    bool started = ConnectCore();
                    lock (_connectionLock)
                        generation = _connectionGeneration;

                    if (epoch != Volatile.Read(ref _reconnectEpoch) || _disconnectRequested)
                        return;

                    if (!started)
                    {
                        if (_settings?.IsConnected == true || _isConnecting)
                            return;
                        CountReconnectFailure();
                        continue;
                    }

                    DateTime deadline = DateTime.UtcNow.AddSeconds(20);
                    while (DateTime.UtcNow < deadline)
                    {
                        if (epoch != Volatile.Read(ref _reconnectEpoch) || _disconnectRequested)
                            return;
                        if (_settings?.IsConnected == true)
                        {
                            _reconnectFailures = 0;
                            _nextReconnectUtc = DateTime.MinValue;
                            return;
                        }

                        if (Volatile.Read(ref _attemptLost) == 1 || _connectionGeneration != generation)
                            break;
                        Thread.Sleep(200);
                    }

                    if (_settings?.IsConnected == true)
                    {
                        _reconnectFailures = 0;
                        _nextReconnectUtc = DateTime.MinValue;
                        return;
                    }

                    if (epoch != Volatile.Read(ref _reconnectEpoch) || _disconnectRequested)
                        return;

                    CountReconnectFailure();
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"Twitch reconnect failed: {ex.Message}");
                if (epoch == Volatile.Read(ref _reconnectEpoch) && !_disconnectRequested)
                {
                    CountReconnectFailure();
                    retryAfterFailure = true;
                }
            }
            finally
            {
                if (epoch == Volatile.Read(ref _reconnectEpoch))
                    Interlocked.Exchange(ref _reconnectInProgress, 0);
            }

            if (retryAfterFailure && epoch == Volatile.Read(ref _reconnectEpoch) && !_disconnectRequested)
                BeginReconnect(null);
        }

        private void CountReconnectFailure()
        {
            int failures = Interlocked.Increment(ref _reconnectFailures);
            TimeSpan delay = ReconnectDelay(failures);
            _nextReconnectUtc = DateTime.UtcNow.Add(delay);
            Logger.Twitch($"Twitch reconnect attempt failed ({failures}). Next try in {delay.TotalSeconds:0}s.");
        }

        #region Twitch Client Event Handlers

        private void OnClientConnected(object sender, OnConnectedArgs e)
        {
            if (!IsCurrentAttempt(sender))
            {
                IgnoreAbandoned(sender, "connect");
                return;
            }

            _isConnecting = false;
            _connectionTimeoutToken?.Cancel();

            var client = (TwitchClient)sender;
            Logger.Twitch($"Twitch connected client={ClientId(client)}");

            if (!string.IsNullOrEmpty(_settings.ChannelName))
                client.JoinChannel(_settings.ChannelName.ToLowerInvariant());
        }

        private void OnJoinedChannel(object sender, OnJoinedChannelArgs e)
        {
            if (!IsCurrentAttempt(sender))
            {
                IgnoreAbandoned(sender, "join");
                return;
            }

            var settings = CAPChatInteractiveMod.Instance.Settings.GlobalSettings;
            string modVer = settings.modVersion;

            _isConnecting = false;
            _connectionTimeoutToken?.Cancel();
            _settings.IsConnected = true;
            _reconnectFailures = 0;
            _nextReconnectUtc = DateTime.MinValue;
            _attemptLost = 0;
            OnConnected?.Invoke(_settings.ChannelName);



            //Logger.Debug($"Channel join confirmed for: {_settings.ChannelName}");

            // Send connection message if configured
            var joinedClient = (TwitchClient)sender;
            if (_settings.AutoConnect)
            {
                Task.Delay(1000).ContinueWith(t =>
                {
                    if (IsCurrentAttempt(joinedClient) && IsConnected)
                    {
                        joinedClient.SendMessage(e.Channel, $"[CAP] Rimworld Interactive Chat Service version {modVer} activated!", false);
                    }
                });
            }

            // Lets leave this one permanent for the logs since it's a critical milestone in the connection process and can help with debugging connection issues
            Logger.Twitch($"SUCCESS: Joined channel: {e.Channel} client={ClientId(joinedClient)}");
            // Causes error on startup with DefOf MessageTypeDefOf because not initialized yet
            // Messages.Message($"Connected to Twitch: {_settings.ChannelName}");
        }

        private void OnChatMessageReceived(object sender, OnMessageReceivedArgs e)
        {
            if (!IsCurrentAttempt(sender))
                return;

            var message = e.ChatMessage;
            if (message != null && ShouldDropDuplicate(message.Id, "chat"))
                return;

            // Check if forceUseWhisper is enabled
            if (_settings.forceUseWhisper)
            {
                // Check if timer is enabled (> 0 seconds)
                if (_settings.forceUseWhisperMessageTimer > 0)
                {
                    // Calculate time since last reminder
                    var timeSinceLastReminder = DateTime.Now - _lastWhisperReminderTime;
                    int reminderIntervalSeconds = _settings.forceUseWhisperMessageTimer;

                    // Send reminder if enough time has passed
                    if (timeSinceLastReminder.TotalSeconds >= reminderIntervalSeconds)
                    {
                        // SendMessage($"Please use whispers for commands. Type: /w {_settings.BotUsername} [command]");
                        _lastWhisperReminderTime = DateTime.Now;
                    }
                }

                // Always ignore commands in public chat when forceUseWhisper is enabled
                // (Don't return early, just skip command processing)
                Logger.Debug($"Ignoring public chat message (forceUseWhisper enabled): {message.Message}");
            }

            // Always create the message wrapper and log/viewer activity
            var messageWrapper = new ChatMessageWrapper(
                username: message.Username,
                message: message.Message,
                platform: "Twitch",
                platformUserId: message.UserId,
                channelId: _settings.ChannelName,
                platformMessage: message,
                customRewardId: message.CustomRewardId,
                bits: message.Bits,
                shouldIgnoreForCommands: _settings.forceUseWhisper, // Add this flag
                isWhisper: false
            );

            LongEventHandler.QueueLongEvent(() =>
            {
                ProcessMessageOnMainThread(messageWrapper);
            }, null, false, null, showExtraUIInfo: false, forceHideUI: true);
        }

        private void OnWhisperMessageReceived(object sender, OnWhisperReceivedArgs e)
        {
            if (!IsCurrentAttempt(sender))
                return;

            var whisper = e.WhisperMessage;
            if (whisper != null && ShouldDropDuplicate(whisper.MessageId, "whisper"))
                return;
            Logger.Debug($"Twitch whisper from {whisper.Username}: {whisper.Message}");

            // Create unified whisper wrapper
            var whisperWrapper = new ChatMessageWrapper(
                username: whisper.Username,
                message: whisper.Message,
                platform: "Twitch",
                platformUserId: whisper.UserId,
                channelId: "WHISPER", // Special identifier for whispers
                platformMessage: whisper,
                isWhisper: true
            );

            // Use RimWorld's thread-safe event handler
            LongEventHandler.QueueLongEvent(() =>
            {
                ProcessWhisperOnMainThread(whisperWrapper);
            }, null, false, null, showExtraUIInfo: false, forceHideUI: true);
        }

        private void OnRaidNotificationReceived(object sender, OnRaidNotificationArgs e)
        {
            if (!CAPChatInteractiveMod.Instance.Settings.GlobalSettings.TwitchRaidsEnabled)
            {
                Logger.Debug("Twitch raid detected but feature disabled in settings.");
                return;
            }

            var raid = e.RaidNotification;
            string raiderChannel = raid?.MsgParamLogin ?? raid?.Login ?? e.Channel ?? "UnknownRaider";

            int viewerCount = 0;
            if (int.TryParse(raid?.MsgParamViewerCount, out int parsedCount))
                viewerCount = parsedCount;

            // Per-raider debounce using the (now active) _recentRaiders map to ignore duplicate notifs for same channel
            if (_recentRaiders.TryGetValue(raiderChannel, out DateTime lastNotif) &&
                (DateTime.Now - lastNotif).TotalSeconds < RaidDebounceSeconds)
            {
                Logger.Debug($"Ignoring duplicate raid notification from @{raiderChannel} (within {RaidDebounceSeconds}s).");
                return;
            }
            _recentRaiders[raiderChannel] = DateTime.Now;

            Logger.Twitch($"TWITCH RAID DETECTED! From: {raiderChannel} with ~{viewerCount} viewers");

            // Queue to main thread: WindowStack.Add and SendMessage must be main-thread only
            LongEventHandler.QueueLongEvent(() =>
            {
                // Guard on main thread — ProgramState can change between IRC event and queue
                if (!IsColonyReadyForTwitchRaid(out string notReadyReason))
                {
                    Logger.Twitch(
                        $"[RAID JOIN] Ignored @{raiderChannel} raid — not in an active colony game ({notReadyReason}). " +
                        "No join window / no faction / no raid will run (prevents menu/load corruption).");
                    try
                    {
                        SendMessage(
                            $"[RICS] Twitch raid from @{raiderChannel} detected, but RimWorld is not in an active colony game " +
                            $"(menu/loading). Raid ignored — load your save first.");
                    }
                    catch { /* SendMessage may fail off-play */ }
                    return;
                }

                StartRaidJoinCollection(raiderChannel, viewerCount);
            }, null, false, null, showExtraUIInfo: false);
        }

        /// <summary>
        /// True only when it is safe to open join UI, create factions, and spawn a raid.
        /// False on main menu, during load, entry screens, or with no world/map.
        /// </summary>
        public static bool IsColonyReadyForTwitchRaid(out string reason)
        {
            try
            {
                if (Current.ProgramState != ProgramState.Playing)
                {
                    reason = $"ProgramState={Current.ProgramState}";
                    return false;
                }

                if (Current.Game == null)
                {
                    reason = "Current.Game is null";
                    return false;
                }

                // World + faction manager must exist (menu / mid-load do not)
                if (Find.World == null || Find.FactionManager == null)
                {
                    reason = "World or FactionManager not ready";
                    return false;
                }

                // Prefer current map if it is a player home; else any player home map
                Map map = Find.CurrentMap;
                if (map != null && map.IsPlayerHome)
                {
                    reason = null;
                    return true;
                }

                map = Find.AnyPlayerHomeMap;
                if (map == null)
                {
                    reason = "no player home map";
                    return false;
                }

                reason = null;
                return true;
            }
            catch (Exception ex)
            {
                reason = "exception: " + ex.Message;
                return false;
            }
        }

        /// <summary>Map to spawn the raid on (current home if possible, else any player home).</summary>
        public static Map GetTwitchRaidTargetMap()
        {
            if (Find.CurrentMap != null && Find.CurrentMap.IsPlayerHome)
                return Find.CurrentMap;
            return Find.AnyPlayerHomeMap;
        }

        /// <summary>Abort join window without spawning a raid (menu/quit mid-collection).</summary>
        public void CancelRaidJoinCollection(string reason)
        {
            if (!_raidJoinWindowActive && _raidJoinList.Count == 0)
                return;

            Logger.Twitch($"[RAID JOIN] Cancelled — {reason}");
            _raidJoinWindowActive = false;
            _raidJoinList.Clear();
            _primaryRaiderName = null;
            _raidJoinCountFromIrc = 0;
            _raidJoinCountFromChat = 0;
            _raidJoinCountFromCommand = 0;
            IncidentWorker_TwitchRaid.CurrentRaidUsernames.Clear();
        }

        public void StartRaidJoinCollection(string raiderName, int viewerCount)
        {
            // Safety: never open dialogs or arm the timer outside an active colony session
            if (!IsColonyReadyForTwitchRaid(out string notReadyReason))
            {
                Logger.Twitch($"[RAID JOIN] StartRaidJoinCollection blocked — {notReadyReason}");
                try
                {
                    SendMessage(
                        $"[RICS] Twitch raid from @{raiderName} ignored — not in an active colony game ({notReadyReason}).");
                }
                catch { /* ignore */ }
                return;
            }

            if (_raidJoinWindowActive)
            {
                // === MULTI-RAID SPECIAL CASE: merge instead of clobbering previous raiders ===
                bool added = false;
                if (!string.IsNullOrWhiteSpace(raiderName) &&
                    !_raidJoinList.Contains(raiderName, StringComparer.OrdinalIgnoreCase))
                {
                    _raidJoinList.Add(raiderName);
                    added = true;
                }

                Logger.Twitch($"[RAID JOIN] Merged raid from @{raiderName} (added={added}) | Total: {_raidJoinList.Count} | Primary: {_primaryRaiderName}");

                // Extend window slightly if near end so new raiders from this raid have time to !joinraid or auto-join
                float remaining = GetRaidJoinTimeLeft();
                int windowSec = GetRaidJoinWindowSeconds();
                if (remaining > 0f && remaining < 60f)
                {
                    // Ensure at least ~60s remain for the new group
                    _raidJoinStartTime = DateTime.Now - TimeSpan.FromSeconds(windowSec - 60);
                }

                if (added)
                {
                    SendMessage($"@{raiderName} also raided! Their viewers can still !joinraid (or chat) to join the combined raid.");
                }

                // Do not spawn duplicate dialogs; the existing one polls live data via GetCurrentRaidJoinList/GetRaidJoinTimeLeft
                return;
            }

            // Normal path: first (or new after previous ended) raid
            _raidJoinList.Clear();
            _raidJoinCountFromIrc = 0;
            _raidJoinCountFromChat = 0;
            _raidJoinCountFromCommand = 0;
            if (!string.IsNullOrWhiteSpace(raiderName))
                _raidJoinList.Add(raiderName);
            _raidJoinStartTime = DateTime.Now;
            _raidJoinWindowActive = true;
            _primaryRaiderName = raiderName;

            int joinWindowSec = GetRaidJoinWindowSeconds();
            bool chatFallback = CAPChatInteractiveMod.Instance?.Settings?.GlobalSettings?.TwitchRaidsAutoAddChatDuringWindow ?? true;
            Logger.Twitch($"[RAID JOIN] Window opened for @{raiderName} | list={_raidJoinList.Count} | window={joinWindowSec}s | chatAutoAdd={chatFallback}");

            // Show nice countdown dialog (only for the initiating raid of a collection)
            Find.WindowStack.Add(new Dialog_TwitchRaidJoin(raiderName, viewerCount));

            string chatHint = chatFallback
                ? "chat or type !joinraid"
                : "type !joinraid";
            SendMessage($"@{raiderName} just raided us! {chatHint.CapitalizeFirst()} — anyone who participates in the next {joinWindowSec} seconds will be in the raid!");
        }

        public void ProcessJoinRaidCommand(string username)
        {
            if (!_raidJoinWindowActive)
            {
                SendMessage($"@{username} { "RICS.CC.joinraid.noRaid".Translate() }");
                return;
            }

            if (_raidJoinList.Contains(username, StringComparer.OrdinalIgnoreCase))
            {
                SendMessage($"@{username} { "RICS.CC.joinraid.alreadyJoined".Translate() }");
                return;
            }

            if (TryAddRaidJoiner(username, "command"))
                SendMessage($"@{username} joined the raid! ({_raidJoinList.Count} total)");
        }

        /// <summary>
        /// Triggers the RimWorld raid immediately with the current list of raiders, bypassing any remaining time on the join window.
        /// </summary>
        /// <param name="raiderName">The name of the raider who initiated the raid.</param>
        /// <param name="totalRaiders">The total number of raiders participating in the raid.</param>
        public void TriggerRaidNow(string raiderName, int totalRaiders)
        {
            if (!IsColonyReadyForTwitchRaid(out string notReadyReason))
            {
                Logger.Twitch($"[RAID JOIN] TriggerRaidNow blocked — {notReadyReason}");
                CancelRaidJoinCollection("TriggerRaidNow while not in colony game");
                try
                {
                    SendMessage($"[RICS] Cannot start Twitch raid — not in an active colony game ({notReadyReason}).");
                }
                catch { /* ignore */ }
                return;
            }

            if (!_raidJoinWindowActive && _raidJoinList.Count == 0)
            {
                if (!string.IsNullOrWhiteSpace(raiderName))
                    _raidJoinList.Add(raiderName);
                Logger.Twitch($"[RAID JOIN] Fallback - added raider @{raiderName} to empty list");
            }

            _raidJoinWindowActive = false;

            // Snapshot so we can clear the live list immediately (prevents stale data / double-use)
            var snapshot = new List<string>(_raidJoinList);
            int count = snapshot.Count;
            string primary = !string.IsNullOrWhiteSpace(_primaryRaiderName) ? _primaryRaiderName :
                             (snapshot.Count > 0 ? snapshot[0] : raiderName);

            Logger.Twitch($"[RAID JOIN] TriggerRaidNow called | Snapshot count: {count} | Primary: {primary} | irc={_raidJoinCountFromIrc} chat={_raidJoinCountFromChat} cmd={_raidJoinCountFromCommand}");

            // Transfer to the static used by worker, then clear our collection list
            IncidentWorker_TwitchRaid.CurrentRaidUsernames.Clear();
            IncidentWorker_TwitchRaid.CurrentRaidUsernames.AddRange(snapshot);
            _raidJoinList.Clear();
            _primaryRaiderName = null;
            _raidJoinCountFromIrc = 0;
            _raidJoinCountFromChat = 0;
            _raidJoinCountFromCommand = 0;

            Logger.Twitch($"[RAID JOIN] Manual raid start. Final raiders: {IncidentWorker_TwitchRaid.CurrentRaidUsernames.Count}");
            Logger.Twitch($"[RAID JOIN] Names sent: {string.Join(", ", IncidentWorker_TwitchRaid.CurrentRaidUsernames)}");

            TryTriggerRimWorldRaid(primary, count > 0 ? count : totalRaiders);
        }

        private void TryTriggerRimWorldRaid(string raiderName, int viewerCount)
        {
            // === NEW: One-time guard to prevent timer + button double-fire ===
            if ((DateTime.Now - _lastRaidTriggerTime).TotalSeconds < 5)
            {
                Logger.Debug("Raid already triggered in last 5 seconds - ignoring duplicate call.");
                return;
            }

            // Hard gate: never create factions / run incidents on menu or during load
            if (!IsColonyReadyForTwitchRaid(out string notReadyReason))
            {
                Logger.Twitch(
                    $"[CUSTOM FACTION RAID] Aborted for @{raiderName} — not ready ({notReadyReason}). " +
                    "Clearing raid lists so a later load is not poisoned.");
                IncidentWorker_TwitchRaid.CurrentRaidUsernames.Clear();
                CancelRaidJoinCollection("TryTrigger while not ready");
                return;
            }

            Map map = GetTwitchRaidTargetMap();
            if (map == null)
            {
                Logger.Twitch($"[CUSTOM FACTION RAID] Aborted for @{raiderName} — no player home map.");
                IncidentWorker_TwitchRaid.CurrentRaidUsernames.Clear();
                try
                {
                    SendMessage($"[RICS] Twitch raid from @{raiderName} skipped — no colony map (traveling?).");
                }
                catch { /* ignore */ }
                return;
            }

            var globalSettings = CAPChatInteractiveMod.Instance.Settings.GlobalSettings;

            if (viewerCount < globalSettings.TwitchRaidMinRaiders)
            {
                Logger.Debug($"Raid from {raiderName} ignored - only {viewerCount} viewers (min required: {globalSettings.TwitchRaidMinRaiders})");
                IncidentWorker_TwitchRaid.CurrentRaidUsernames.Clear();
                return;
            }

            // Normal debounce
            if ((DateTime.Now - _lastRaidTriggerTime).TotalSeconds < RaidDebounceSeconds)
            {
                Logger.Debug("Raid debounce active - ignoring duplicate trigger.");
                return;
            }

            _lastRaidTriggerTime = DateTime.Now;

            int raiderCount = Math.Max(0, viewerCount); // the 'viewerCount' param here is actually the collected named raider count at trigger time

            // Static tier faction (research + start tech). Threat/points scale strength within tier.
            // Only reached when IsColonyReadyForTwitchRaid — safe for FactionManager.
            var gearTier = TwitchRaidGearTier.Resolve(map, out string tierNotes);
            Faction raidFaction = TwitchRaidGearTier.GetOrCreateFaction(gearTier);
            if (raidFaction == null)
            {
                Logger.Twitch($"[CUSTOM FACTION RAID] Aborted for @{raiderName} — no raid faction available.");
                IncidentWorker_TwitchRaid.CurrentRaidUsernames.Clear();
                return;
            }

            Logger.Twitch(
                $"[CUSTOM FACTION RAID] @{raiderName} | raiders={raiderCount} | onlyRaiders={globalSettings.TwitchRaidsOnlyRaiders} | {tierNotes} | faction={raidFaction?.def?.defName ?? "null"}");

            IncidentParms parms = StorytellerUtility.DefaultParmsNow(IncidentCategoryDefOf.ThreatBig, map);
            parms.forced = true;
            parms.faction = raidFaction;
            parms.target = map;

            float basePoints = parms.points;
            float raidBonus = Mathf.Clamp(raiderCount * 80f, 200f, 4000f);
            parms.points = Mathf.Min(basePoints + raidBonus, basePoints * 2.5f);
            Logger.Twitch($"[CUSTOM FACTION RAID] Threat points base={basePoints:F0} +bonus → {parms.points:F0} (scales combatPower within {gearTier})");

            parms.raidArrivalMode = PawnsArrivalModeDefOf.EdgeWalkIn;
            if (!HasValidEdgeForRaid(map))
            {
                parms.raidArrivalMode = Rand.Chance(0.6f) ? PawnsArrivalModeDefOf.EdgeDrop : PawnsArrivalModeDefOf.CenterDrop;
            }
            parms.raidStrategy = RaidStrategyDefOf.ImmediateAttack;

            var twitchRaidWorker = new IncidentWorker_TwitchRaid { def = IncidentDefOf.RaidEnemy };

            bool success = twitchRaidWorker.TryExecute(parms);

            string raidMessage = success
                ? $"[RICS] INCOMING TWITCH RAID! @{raiderName} brought {raiderCount} named raiders to the colony!"
                : $"[RICS] Twitch raid from @{raiderName} detected, but storyteller refused the raid.";

            Messages.Message(raidMessage, success ? MessageTypeDefOf.ThreatBig : MessageTypeDefOf.NegativeEvent);
            SendMessage(raidMessage);

            if (success)
            {
                TaggedString letterLabel = "RICS.TwitchRaid.LetterLabel".Translate(raiderName, raiderCount);
                TaggedString letterText = "RICS.TwitchRaid.LetterText".Translate(raiderName, raiderCount);
                LookTargets lookTargets = BuildTwitchRaidLookTargets(map, parms);
                if (lookTargets != null)
                {
                    Find.LetterStack.ReceiveLetter(
                        letterLabel,
                        letterText,
                        LetterDefOf.ThreatBig,
                        lookTargets);
                }
                else
                {
                    Find.LetterStack.ReceiveLetter(letterLabel, letterText, LetterDefOf.ThreatBig);
                }
            }

            IncidentWorker_TwitchRaid.ClearLastSpawnedRaiders();

            Logger.Twitch($"Custom faction raid completed. Faction: {raidFaction.Name} | Success: {success}");
        }

        // Per-streamer runtime FactionDefs removed — use TwitchRaidGearTier.GetOrCreateFaction
        // (static XML defs survive save/load; streamer name stays on the letter/chat only).

        /// <summary>
        /// Jump target for the Twitch raid letter.
        /// Raiders already on the map are preferred. Drop pods have not landed yet, so use the arrival cell.
        /// </summary>
        private static LookTargets BuildTwitchRaidLookTargets(Map map, IncidentParms parms)
        {
            List<Pawn> spawned = IncidentWorker_TwitchRaid.LastSpawnedRaiders;
            if (spawned != null)
            {
                List<Pawn> onMap = spawned.Where(p => p != null && p.Spawned && p.Map != null).ToList();
                if (onMap.Count > 0)
                    return new LookTargets(onMap);
            }

            if (map != null && parms != null && parms.spawnCenter.IsValid)
                return new LookTargets(parms.spawnCenter, map);

            return null;
        }

        /// <summary>
        /// Simple check if EdgeWalkIn is likely to work on this map.
        /// Returns false on very small maps, islands, or certain Anomaly setups with no usable edge cells.
        /// </summary>
        private static bool HasValidEdgeForRaid(Map map)
        {
            if (map == null) return false;

            // Quick heuristic: if the map is tiny (< 50x50) or has very few edge cells, drop is safer
            if (map.Size.x < 50 || map.Size.z < 50)
                return false;

            // More accurate check - see if we can find at least a few valid edge cells
            int validEdgeCells = 0;
            foreach (IntVec3 cell in map.AllCells)
            {
                if (cell.x == 0 || cell.x == map.Size.x - 1 || cell.z == 0 || cell.z == map.Size.z - 1)
                {
                    if (cell.Walkable(map))
                    {
                        validEdgeCells++;
                        if (validEdgeCells >= 8) return true;   // good enough
                    }
                }
            }

            return validEdgeCells >= 4;   // at least a small edge available
        }

        public void UpdateRaidJoinTimer()
        {
            if (!_raidJoinWindowActive) return;

            // Player quit to menu / loading mid-window — never fire a raid or touch factions
            if (!IsColonyReadyForTwitchRaid(out string notReadyReason))
            {
                CancelRaidJoinCollection($"left active colony during join window ({notReadyReason})");
                return;
            }

            int windowSec = GetRaidJoinWindowSeconds();
            // Logger.Twitch($"[RAID JOIN] Timer tick - seconds left: {windowSec - (DateTime.Now - _raidJoinStartTime).TotalSeconds:F1} | Current list count: {_raidJoinList.Count}");

            if ((DateTime.Now - _raidJoinStartTime).TotalSeconds >= windowSec)
            {
                _raidJoinWindowActive = false;

                var snapshot = new List<string>(_raidJoinList);
                int count = snapshot.Count;
                string primary = !string.IsNullOrWhiteSpace(_primaryRaiderName) ? _primaryRaiderName :
                                 (count > 0 ? snapshot[0] : "UnknownRaider");

                Logger.Twitch($"[RAID JOIN] Window closed | total={count} | via IRC JOIN={_raidJoinCountFromIrc} | via chat={_raidJoinCountFromChat} | via !joinraid={_raidJoinCountFromCommand}");
                Logger.Twitch($"[RAID JOIN] Timer expired - final list: {string.Join(", ", snapshot)}");

                IncidentWorker_TwitchRaid.CurrentRaidUsernames.Clear();
                IncidentWorker_TwitchRaid.CurrentRaidUsernames.AddRange(snapshot);
                _raidJoinList.Clear();
                _primaryRaiderName = null;
                _raidJoinCountFromIrc = 0;
                _raidJoinCountFromChat = 0;
                _raidJoinCountFromCommand = 0;

                TryTriggerRimWorldRaid(primary, count);
            }
        }

        #region Twitch Client Event Handlers

        private void ProcessMessageOnMainThread(ChatMessageWrapper messageWrapper)
        {
            try
            {
                // Update viewer activity
                Viewers.UpdateViewerActivity(messageWrapper);

                // Log message for chat display
                ChatMessageLogger.AddMessage(messageWrapper.Username, messageWrapper.Message, "Twitch");

                // Notify subscribers about the message
                OnMessageReceived?.Invoke(messageWrapper.Username, messageWrapper.Message);

                // Check if we should process commands for this message
                if (!messageWrapper.ShouldIgnoreForCommands)
                {
                    ChatCommandProcessor.ProcessMessage(messageWrapper);
                }
                else
                {
                    Logger.Debug($"Skipping command processing (ShouldIgnoreForCommands=true): {messageWrapper.Message}");
                }

                // Raid join fallback: Twitch IRC JOIN (OnUserJoined) is often delayed ~2+ min or missing entirely.
                // Anyone who chats during the window is added when the setting is on (default true).
                TryAutoAddChatterDuringRaidWindow(messageWrapper.Username);

                // Example: Check for first-time chatters
                if (messageWrapper.PlatformMessage is ChatMessage twitchMessage &&
                    twitchMessage.IsFirstMessage)
                {
                    SendMessage($"Welcome to the stream, @{messageWrapper.Username}! Type !help for available commands.");
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"Error processing Twitch message: {ex.Message}");
            }
        }

        /// <summary>
        /// During an active raid join window, optionally add anyone who chats (not only IRC JOIN).
        /// Compensates for Twitch not sending reliable JOIN events for raiders.
        /// </summary>
        private void TryAutoAddChatterDuringRaidWindow(string username)
        {
            if (!_raidJoinWindowActive || string.IsNullOrWhiteSpace(username))
                return;

            var gs = CAPChatInteractiveMod.Instance?.Settings?.GlobalSettings;
            if (gs == null || !gs.TwitchRaidsAutoAddChatDuringWindow)
                return;

            TryAddRaidJoiner(username, "chat");
        }

        private void ProcessWhisperOnMainThread(ChatMessageWrapper whisperWrapper)
        {
            try
            {
                Logger.Debug($"Processing whisper from {whisperWrapper.Username}: {whisperWrapper.Message}");

                // Log whisper for display (check if AddMessage supports isWhisper parameter)
                ChatMessageLogger.AddMessage(
                    whisperWrapper.Username,
                    whisperWrapper.Message,
                    "Twitch"
                );

                // Check service-specific whisper settings
                bool shouldProcessWhisper = _settings.useWhisperForCommands;

                if (shouldProcessWhisper)
                {
                    Logger.Debug($"Processing whisper as command: {whisperWrapper.Message}");
                    ChatCommandProcessor.ProcessMessage(whisperWrapper);
                }
                else
                {
                    Logger.Debug($"Whisper commands disabled for Twitch service, ignoring whisper from {whisperWrapper.Username}");
                }

                // Fire the whisper received event
                OnWhisperReceived?.Invoke(whisperWrapper.Username, whisperWrapper.Message);
            }
            catch (Exception ex)
            {
                Logger.Error($"Error processing Twitch whisper: {ex.Message}");
            }
        }

        private void OnConnectionError(object sender, OnConnectionErrorArgs e)
        {
            Logger.Error($"Twitch connection error: {e.Error}");
            _settings.IsConnected = false;
            _isConnecting = false;
            _connectionTimeoutToken?.Cancel();
            // Messages.Message removed — can fire before MessageTypeDefOf is initialized
        }

        private void OnClientDisconnected(object sender, OnDisconnectedEventArgs e)
        {
            var client = sender as TwitchClient;
            int clientId = ClientId(client);
            Logger.Twitch($"Disconnected from Twitch client={clientId}");

            // _Reconnect calls Open as soon as this returns. Detach first so that
            // ghost socket cannot deliver chat into RICS.
            SafeUnsubscribeFromEvents(client);

            bool live;
            lock (_connectionLock)
            {
                live = ReferenceEquals(client, _client);
                if (live)
                {
                    _client = null;
                    _isConnecting = false;
                    _connectionTimeoutToken?.Cancel();
                    _connectionGeneration++;
                    if (_settings != null)
                        _settings.IsConnected = false;
                }
            }

            if (!live)
            {
                Logger.Twitch($"Ignoring disconnect from stale client={clientId}");
                QueueDrop(client, "stale-disconnect");
                return;
            }

            try
            {
                OnDisconnected?.Invoke(_settings?.ChannelName ?? "Unknown");
            }
            catch (Exception invokeEx)
            {
                Logger.Warning($"Twitch disconnect listeners failed: {invokeEx.Message}");
            }

            if (_disconnectRequested)
                return;

            DateTime now = DateTime.UtcNow;
            if (now < _ignoreDisconnectUntil)
            {
                Logger.Twitch($"Ignoring extra Twitch disconnect client={clientId}");
                _attemptLost = 1;
                if (Volatile.Read(ref _reconnectInProgress) == 0)
                    BeginReconnect(client);
                return;
            }

            _ignoreDisconnectUntil = now.Add(DisconnectDebounce);
            BeginReconnect(client);
        }

        private void OnClientError(object sender, OnErrorEventArgs e)
        {
            Logger.Error($"Twitch client error: {e.Exception.Message}");
            _isConnecting = false;
            _connectionTimeoutToken?.Cancel();
        }

        private void OnIncorrectLogin(object sender, OnIncorrectLoginArgs e)
        {
            Logger.Error($"Twitch login failed: Invalid credentials - Exception: {e.Exception.Message}");
            lock (_connectionLock)
            {
                _disconnectRequested = true;
                _settings.IsConnected = false;
                _isConnecting = false;
                _connectionTimeoutToken?.Cancel();
                _connectionGeneration++;
            }

            CancelReconnect();

            // Detailed guidance stays in the log only (Messages.Message removed — can fire before MessageTypeDefOf is initialized)
            Logger.Error("Twitch login failed. Possible issues: OAuth token expired/invalid, Bot username doesn't match token account, Token not a 'Bot Chat Token', or regenerate at twitchtokengenerator.com");
        }

        public static void OnUserJoined(object sender, OnUserJoinedArgs e)
        {
            var service = CAPChatInteractiveMod.Instance?.TwitchService;
            if (service == null)
                return;

            // Always log at Twitch level so we can tell platform vs RICS if JOINs never fire
            string name = e?.Username ?? "(null)";
            Logger.Twitch($"[RAID JOIN] OnUserJoined event received for @{name} | windowActive={service._raidJoinWindowActive}");

            // Queue to main thread because list mutation + logs are touched by UI/timer too; TwitchLib events can arrive off-thread
            LongEventHandler.QueueLongEvent(() => service.ProcessUserJoined(e.Username), null, false, null, showExtraUIInfo: false);
        }

        public void ProcessUserJoined(string username)
        {
            Logger.Twitch($"[RAID JOIN] ProcessUserJoined @{username} | Window active: {_raidJoinWindowActive} | list: {_raidJoinList.Count}");

            if (!_raidJoinWindowActive)
            {
                Logger.Twitch($"[RAID JOIN] Ignored @{username} - window is no longer active (JOIN may have arrived late — extend join window if this is common)");
                return;
            }

            TryAddRaidJoiner(username, "irc");
        }

        /// <summary>
        /// Shared add path for IRC JOIN, chat auto-add, and !joinraid.
        /// Ignores bot/self and duplicates. Returns true if the username was newly added.
        /// </summary>
        private bool TryAddRaidJoiner(string username, string source)
        {
            if (string.IsNullOrWhiteSpace(username))
                return false;

            username = username.Trim();

            // Never put the bot account in the raid roster
            if (!string.IsNullOrEmpty(_settings?.BotUsername) &&
                string.Equals(username, _settings.BotUsername, StringComparison.OrdinalIgnoreCase))
            {
                Logger.Twitch($"[RAID JOIN] Skipped bot account @{username} (source={source})");
                return false;
            }

            if (_raidJoinList.Contains(username, StringComparer.OrdinalIgnoreCase))
            {
                if (source == "irc")
                    Logger.Twitch($"[RAID JOIN] @{username} already in list - skipping (source={source})");
                return false;
            }

            _raidJoinList.Add(username);
            switch (source)
            {
                case "irc":
                    _raidJoinCountFromIrc++;
                    break;
                case "chat":
                    _raidJoinCountFromChat++;
                    break;
                case "command":
                    _raidJoinCountFromCommand++;
                    break;
            }

            Logger.Twitch($"[RAID JOIN] SUCCESS - Added @{username} via {source} | total={_raidJoinList.Count} (irc={_raidJoinCountFromIrc}, chat={_raidJoinCountFromChat}, cmd={_raidJoinCountFromCommand})");
            return true;
        }

        public string ProcessUserJoinRaidCommand(ChatMessageWrapper message)
        {
            if (!_raidJoinWindowActive)
            {
                return "RICS.CC.joinraid.noRaid".Translate();
            }
            if (_raidJoinList.Contains(message.Username, StringComparer.OrdinalIgnoreCase))
            {
                return "RICS.CC.joinraid.alreadyJoined".Translate();
            }
            if (TryAddRaidJoiner(message.Username, "command"))
                return "RICS.CC.joinraid.success".Translate();
            return "RICS.CC.joinraid.alreadyJoined".Translate();
        }

        public List<string> GetCurrentRaidJoinList()
        {
            return new List<string>(_raidJoinList);
        }

        /// <summary>
        /// Returns remaining seconds in the raid join window (single source of truth).
        /// Used by both full and compact dialogs so countdown stays accurate even
        /// if the mini dialog is opened later or after view switches.
        /// </summary>
        public float GetRaidJoinTimeLeft()
        {
            if (!_raidJoinWindowActive || _raidJoinStartTime == DateTime.MinValue)
                return 0f;
            float elapsed = (float)(DateTime.Now - _raidJoinStartTime).TotalSeconds;
            return Mathf.Max(0f, GetRaidJoinWindowSeconds() - elapsed);
        }

        public static void OnUserLeft(object sender, OnUserLeftArgs e)
        {
            Logger.Message($"User left: {e.Username}  {sender}");
            // Additional logic for mods to hook into
        }

        #endregion

        public void SendMessage(string message)
        {
            if (!IsConnected || string.IsNullOrEmpty(_settings.ChannelName))
                return;

            // Split message if needed
            var messages = MessageSplitter.SplitMessage(message, "twitch");

            foreach (var msg in messages)
            {
                SendSingleMessage(msg);

                // Add a small delay between messages to ensure they're sent in order
                if (messages.Count > 1)
                {
                    System.Threading.Thread.Sleep(200); // 200ms delay between messages
                }
            }
        }


        /// <summary>
        /// Sends private whisper via Helix API (required since Twitch deprecated IRC whispers).
        /// Falls back to public @reply if ClientId missing or API fails.
        /// </summary>
        /// <summary>
        /// Sends private whisper via Helix API (replaces obsolete IRC whisper).
        /// Uses newRecipient: false (allows 10k chars). Our messages are always < 500 chars so safe.
        /// Falls back to public @reply on any error (no ClientId, rate limit, missing scope, etc.).
        /// </summary>
        /// <summary>
        /// Sends private whisper via Helix API (replaces obsolete IRC whisper).
        /// Uses newRecipient: false (allows 10k chars). Our messages are always < 500 chars so safe.
        /// Falls back to public @reply on any error (no ClientId, rate limit, missing scope, etc.).
        ///
        /// Sends private whisper via Helix API (replaces obsolete IRC whisper).
        /// 
        /// OFFICIAL TWITCH HELIX WHISPER LIMITS (March 2026):
        /// 
        /// 1. Daily unique recipients: MAX 40 per day (resets midnight Pacific Time)
        ///    → This is the hard limit that matters most for big streamers.
        /// 
        /// 2. Rate limits:
        ///    • 3 whispers per second
        ///    • 100 whispers per minute
        /// 
        /// 3. Message length:
        ///    • First whisper to a user today = 500 characters max
        ///    • Repeat whispers to same user = 10,000 characters max
        ///    (We use newRecipient: false so we always get the higher limit)
        /// 
        /// 4. Other requirements:
        ///    • Bot account MUST have a verified phone number
        ///    • Twitch can silently drop whispers (returns 204 success anyway)
        ///    • Verified bots get NO higher limits
        /// 
        /// RICS impact: We only whisper in response to viewer commands, so we stay well under limits.
        /// Fallback to public @reply is already built-in and safe.
        /// 
        /// Source: https://dev.twitch.tv/docs/chat/whispers/
        /// </summary>
        public async Task SendWhisperAsync(string username, string message)
        {
            if (!IsConnected || string.IsNullOrEmpty(username) || _helixApi == null)
            {
                SendMessage($"@{username} {message}");
                return;
            }

            try
            {
                string fromUserId = await GetBotUserIdAsync();
                string toUserId = await GetUserIdAsync(username);

                if (string.IsNullOrEmpty(fromUserId) || string.IsNullOrEmpty(toUserId))
                {
                    Logger.Warning($"Could not resolve User ID for whisper to {username} — falling back to public");
                    SendMessage($"@{username} {message}");
                    return;
                }

                await _helixApi.Helix.Whispers.SendWhisperAsync(
                    fromUserId,
                    toUserId,
                    message,
                    newRecipient: false
                );

                _lastMessageTime = DateTime.Now;
                Logger.Debug($"✅ Private whisper sent to @{username}");
            }
            catch (Exception ex)
            {
                Logger.Error($"Helix whisper failed to @{username}: {ex.Message} — falling back to public");
                SendMessage($"@{username} {message}");
            }
        }

        private async Task<string> GetBotUserIdAsync()
        {
            return await GetUserIdAsync(_settings.BotUsername ?? _settings.ChannelName);
        }

        private async Task<string> GetUserIdAsync(string login)
        {
            if (_userIdCache.TryGetValue(login.ToLowerInvariant(), out var cached)) return cached;

            try
            {
                var response = await _helixApi.Helix.Users.GetUsersAsync(logins: new List<string> { login });
                var user = response.Users.FirstOrDefault();
                if (user != null)
                {
                    _userIdCache[login.ToLowerInvariant()] = user.Id;
                    return user.Id;
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"User ID lookup failed for {login}: {ex.Message}");
            }
            return null;
        }



        private void SendSingleMessage(string message)
        {
            // Rate limiting
            var now = DateTime.Now;
            if (now - _lastMessageTime < _messageDelay)
            {
                System.Threading.Thread.Sleep(_messageDelay - (now - _lastMessageTime));
            }

            try
            {
                _client.SendMessage(_settings.ChannelName.ToLowerInvariant(), message);
                _lastMessageTime = DateTime.Now;
                Logger.Debug($"Sent Twitch message: {message}");
            }
            catch (Exception ex)
            {
                Logger.Error($"Failed to send Twitch message: {ex.Message}");
            }
        }
    }
    #endregion


}
