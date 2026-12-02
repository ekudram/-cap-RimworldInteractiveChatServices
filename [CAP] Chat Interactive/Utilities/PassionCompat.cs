// File: PassionCompat.cs
//
// Copyright (c) Captolamia
// This file is part of CAP Chat Interactive (RICS).
// Licensed under the GNU Affero General Public License v3.0 or later.
// See LICENSE.txt in the project root for full license text.
//
// Optional Vanilla Skills Expanded passion ladder. No VSE types in this DLL.
using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;

namespace CAP_ChatInteractive
{
    /// <summary>
    /// Reads Vanilla Skills Expanded passion defs when that mod is loaded.
    /// VSE stores every passion, including apathy, natural, and critical, on <see cref="SkillRecord.passion"/>.
    /// The next step is <c>passionToIncreaseTo</c>. Burning stays <see cref="Passion.Major"/>.
    /// </summary>
    internal static class PassionCompat
    {
        private const string PackageId = "vanillaexpanded.skills";
        private const string ApathyDefName = "VSE_Apathy";

        private static bool _checked;
        private static bool _active;
        private static bool _logged;
        private static MethodInfo _toDef;
        private static FieldInfo _passions;
        private static FieldInfo _increase;
        private static FieldInfo _indicator;
        private static FieldInfo _learn;
        private static MethodInfo _clearCache;
        private static Type _expertiseType;
        private static FieldInfo _expertiseSkill;

        public static bool IsActive
        {
            get
            {
                Ensure();
                return _active;
            }
        }

        /// <summary>
        /// Moves along VSE <c>passionToIncreaseTo</c> up to <paramref name="steps"/> times.
        /// When <paramref name="capAtBurningUnlessAlreadyBurning"/> is set, a skill that is not already
        /// burning cannot pass burning. A skill that is already burning may step to critical.
        /// </summary>
        public static bool TryAdvance(Passion current, int steps, bool capAtBurningUnlessAlreadyBurning, out Passion result)
        {
            result = current;
            if (steps < 1 || !IsActive)
                return false;

            bool startedBurning = current == Passion.Major;
            for (int i = 0; i < steps; i++)
            {
                if (!TryNext(result, out Passion next))
                    break;
                if (capAtBurningUnlessAlreadyBurning && !startedBurning && !IsAtMostBurning(next))
                    break;
                result = next;
            }

            return result != current;
        }

        public static bool IsApathy(Passion passion)
        {
            if (!IsActive)
                return false;
            Def def = ToDef(passion);
            return def != null && def.defName == ApathyDefName;
        }

        public static string Label(Passion passion)
        {
            Def def = IsActive ? ToDef(passion) : null;
            if (def != null && !string.IsNullOrEmpty(def.label))
                return def.label;
            return passion.ToString();
        }

        /// <summary>
        /// Chat mark for <c>!passion list</c>. Null when VSE is not in use, so the caller keeps the flame marks.
        /// </summary>
        public static string Mark(Passion passion)
        {
            if (!IsActive)
                return null;

            string indicator = null;
            object raw = ToDef(passion);
            if (raw != null && _indicator != null)
                indicator = _indicator.GetValue(raw) as string;

            if (string.IsNullOrEmpty(indicator))
                return " (" + Label(passion) + ")";
            return " " + indicator;
        }

        public static void ClearLearnCache()
        {
            if (!IsActive || _clearCache == null)
                return;
            try
            {
                _clearCache.Invoke(null, null);
            }
            catch (Exception ex)
            {
                LogOnce("Could not clear the Vanilla Skills Expanded learn-rate cache: " + ex.GetType().Name);
                _clearCache = null;
            }
        }

        public static bool TryFindExpertise(string text, out string expertiseLabel, out string parentSkillLabel)
        {
            expertiseLabel = null;
            parentSkillLabel = null;
            if (!IsActive || string.IsNullOrWhiteSpace(text) || _expertiseType == null || _expertiseSkill == null)
                return false;

            try
            {
                Type database = typeof(DefDatabase<>).MakeGenericType(_expertiseType);
                var allDefs = AccessTools.Property(database, "AllDefs")?.GetValue(null) as IEnumerable;
                if (allDefs == null)
                    return false;

                foreach (object item in allDefs)
                {
                    if (item is not Def def || !NameEquals(def, text))
                        continue;

                    expertiseLabel = def.LabelCap;
                    parentSkillLabel = _expertiseSkill.GetValue(def) is SkillDef skill
                        ? skill.LabelCap.ToString()
                        : "a skill";
                    return true;
                }
            }
            catch (Exception ex)
            {
                LogOnce("Could not read Vanilla Skills Expanded expertise: " + ex.GetType().Name);
            }

            return false;
        }

        private static void Ensure()
        {
            if (_checked)
                return;
            _checked = true;

            try
            {
                if (!ModsConfig.IsActive(PackageId))
                    return;

                Type manager = AccessTools.TypeByName("VSE.Passions.PassionManager");
                Type passionDef = AccessTools.TypeByName("VSE.Passions.PassionDef");
                _toDef = AccessTools.Method(manager, "PassionToDef");
                _passions = AccessTools.Field(manager, "Passions");
                _increase = AccessTools.Field(passionDef, "passionToIncreaseTo");
                _indicator = AccessTools.Field(passionDef, "indicatorString");
                _learn = AccessTools.Field(passionDef, "learnRateFactor");
                _clearCache = AccessTools.Method(AccessTools.TypeByName("VSE.Passions.LearnRateFactorCache"), "ClearCache");
                _expertiseType = AccessTools.TypeByName("VSE.Expertise.ExpertiseDef");
                if (_expertiseType != null)
                    _expertiseSkill = AccessTools.Field(_expertiseType, "skill");

                if (_toDef == null || _passions == null || _increase == null)
                {
                    LogOnce("Vanilla Skills Expanded is loaded, but its passion ladder could not be read. !passion will keep the normal three steps.");
                    return;
                }

                _active = true;
            }
            catch (Exception ex)
            {
                LogOnce("Vanilla Skills Expanded passion support did not start: " + ex.GetType().Name);
                _active = false;
            }
        }

        private static bool TryNext(Passion current, out Passion next)
        {
            next = current;
            Def increased = null;
            try
            {
                object currentDef = _toDef.Invoke(null, new object[] { current });
                if (currentDef == null)
                    return false;
                increased = _increase.GetValue(currentDef) as Def;
            }
            catch (Exception ex)
            {
                LogOnce("Could not read the next Vanilla Skills Expanded passion: " + ex.GetType().Name);
                return false;
            }

            if (increased == null)
                return false;

            if (_passions.GetValue(null) is not Array passions)
                return false;

            for (int i = 0; i < passions.Length; i++)
            {
                if (i > byte.MaxValue)
                    return false;
                if (passions.GetValue(i) is Def def && def.defName == increased.defName)
                {
                    next = (Passion)(byte)i;
                    return true;
                }
            }

            return false;
        }

        private static bool IsAtMostBurning(Passion passion)
        {
            if (passion == Passion.None || passion == Passion.Minor || passion == Passion.Major)
                return true;
            if (!TryLearn(passion, out float rate) || !TryLearn(Passion.Major, out float burning))
                return false;
            return rate <= burning + 0.001f;
        }

        private static bool TryLearn(Passion passion, out float rate)
        {
            rate = 0f;
            if (_learn == null)
                return false;
            object def = ToDef(passion);
            if (def == null)
                return false;
            if (_learn.GetValue(def) is float value)
            {
                rate = value;
                return true;
            }

            return false;
        }

        private static Def ToDef(Passion passion)
        {
            if (!_active || _toDef == null)
                return null;
            try
            {
                return _toDef.Invoke(null, new object[] { passion }) as Def;
            }
            catch (Exception ex)
            {
                LogOnce("Could not read a Vanilla Skills Expanded passion: " + ex.GetType().Name);
                return null;
            }
        }

        private static bool NameEquals(Def def, string text)
        {
            return def.defName.Equals(text, StringComparison.OrdinalIgnoreCase)
                   || string.Equals(def.label, text, StringComparison.OrdinalIgnoreCase)
                   || def.LabelCap.ToString().Equals(text, StringComparison.OrdinalIgnoreCase);
        }

        private static void LogOnce(string message)
        {
            if (_logged)
                return;
            _logged = true;
            Logger.Warning("[Passion] " + message);
        }
    }
}
