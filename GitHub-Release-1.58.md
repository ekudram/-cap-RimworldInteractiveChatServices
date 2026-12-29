# RICS 1.58 Changelog

**Released:** December 5, 2026

RimWorld 1.6 and 1.7. Same RICS version on both. This is the last 1.6 build. Later updates are RimWorld 1.7 only.

## ✨ : Added

* Materials in the store have their own Material switch. Turning off Buy no longer stops that material on gear. Turning Material off blocks it on buy, equip, wear, backpack, and price check, including a random material.

## 🧰 : Fixed

* `!karmasettings` shows the decay percent from settings. A rate of 1 says 1%, not 100%.
* Removing a viewer from the pawn queue takes them off the list. It no longer adds starting coins or karma.
* `!bal` karma face follows the karma cap. It stays the same when the cap is 200.
* `!passion` follows Vanilla Skills Expanded when that mod is loaded. A success steps one passion, including apathy. A critical success that reaches burning goes on to critical, the top passion. A critical failure does not clear apathy. If apathy is the only passion, the result is a useless skill or a laugh.
* An unknown skill, an expertise name, or a skill the pawn cannot use no longer takes coins on `!passion`.
* Fixed duplicate Twitch commands after Twitch auto-reconnect.

## 🔤 : Translations

* Store editor Material checkbox, and the chat line when a material is not allowed.

**Full Changelog**: [RICS_1.57...RICS_1.58](https://github.com/ekudram/-cap-RimworldInteractiveChatServices/compare/RICS_1.57...RICS_1.58)
