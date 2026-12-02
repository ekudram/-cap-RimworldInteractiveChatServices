// File: PassionSystem.cs
//
// Copyright (c) Captolamia
// This file is part of CAP Chat Interactive (RICS).
// Licensed under the GNU Affero General Public License v3.0 or later.
// See LICENSE.txt in the project root for full license text.
//
// Handles passion gambling mechanics
using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using Verse;

namespace CAP_ChatInteractive
{
    public static class PassionSystem
    {
        public struct PassionResult
        {
            public string message;
            public bool success;
            public bool alreadyCharged;
        }

        // Per-command settings access (passion settings migrated out of global CAPGlobalChatSettings into CustomData).
        private static CommandSettings GetPassionSettings()
        {
            return CommandSettingsManager.GetSettings("passion");
        }

        public static PassionResult GambleForPassion(Pawn pawn, int wager, Viewer viewer, SkillDef targetSkill = null)
        {
            var result = new PassionResult();
            var rand = new Random();
            double roll = rand.NextDouble() * 100.0;

            var ps = GetPassionSettings();
            double baseSuccessChance = CalculateSuccessChance(wager);
            double criticalSuccessChance = Math.Min(baseSuccessChance * ps.GetCustom<float>("criticalSuccessRatio", 0.2f), ps.GetCustom<float>("maxCriticalSuccessChance", 5.0f));
            double criticalFailChance = Math.Max(ps.GetCustom<float>("criticalFailBaseChance", 10.0f) - (baseSuccessChance * ps.GetCustom<float>("criticalFailReductionFactor", 0.1f)), ps.GetCustom<float>("minCriticalFailChance", 2.0f));

            criticalSuccessChance = Math.Clamp(criticalSuccessChance, 0.0, 100.0);
            criticalFailChance = Math.Clamp(criticalFailChance, 0.0, 100.0);

            var currentPassions = GetPawnPassions(pawn);
            var availableSkills = GetSkillsWithPassionPotential(pawn);

            if (availableSkills.Count == 0)
            {
                result.message = "RICS.PASSION.NoSkillsForPassion".Translate();
                result.success = false;
                result.alreadyCharged = true;
                return result;
            }

            if (targetSkill != null)
            {
                return HandleTargetedSkill(pawn, wager, viewer, targetSkill, roll,
                    baseSuccessChance, criticalSuccessChance, criticalFailChance);
            }

            if (roll < criticalSuccessChance)
            {
                return HandleCriticalSuccess(pawn, wager, viewer, currentPassions, availableSkills);
            }
            else if (roll < criticalSuccessChance + criticalFailChance)
            {
                return HandleCriticalFailure(pawn, wager, viewer, currentPassions, availableSkills);
            }
            else if (roll < criticalSuccessChance + criticalFailChance + baseSuccessChance)
            {
                return HandleSuccess(pawn, wager, viewer, currentPassions, availableSkills);
            }
            else
            {
                result.message = "RICS.PASSION.GeneralFailure".Translate(wager);
                result.success = false;
                result.alreadyCharged = true;
                viewer.TakeCoins(wager);
                return result;
            }
        }

        // ... (HandleTargetedSkill, HandleTargetedSuccess, HandleTargetedCriticalSuccess, HandleTargetedCriticalFailure remain the same structure but with translations - full code below for completeness)

        private static PassionResult HandleTargetedSkill(Pawn pawn, int wager, Viewer viewer,
            SkillDef targetSkill, double roll, double baseSuccessChance,
            double criticalSuccessChance, double criticalFailChance)
        {
            var result = new PassionResult();
            var targetSkillRecord = pawn.skills.GetSkill(targetSkill);

            if (targetSkillRecord == null)
            {
                result.message = "RICS.PASSION.NoSkill".Translate(targetSkill.LabelCap);
                result.success = false;
                result.alreadyCharged = true;
                return result;
            }

            if (roll < criticalSuccessChance)
            {
                return HandleTargetedCriticalSuccess(pawn, wager, viewer, targetSkillRecord);
            }
            else if (roll < criticalSuccessChance + criticalFailChance)
            {
                return HandleTargetedCriticalFailure(pawn, wager, viewer, targetSkillRecord);
            }
            else if (roll < criticalSuccessChance + criticalFailChance + baseSuccessChance)
            {
                return HandleTargetedSuccess(pawn, wager, viewer, targetSkillRecord);
            }
            else
            {
                result.message = "RICS.PASSION.GeneralFailure".Translate(wager); // reuse general failure for consistency
                result.success = false;
                result.alreadyCharged = true;
                viewer.TakeCoins(wager);
                return result;
            }
        }

        private static PassionResult HandleTargetedSuccess(Pawn pawn, int wager, Viewer viewer, SkillRecord targetSkillRecord)
        {
            if (PassionCompat.IsActive)
                return ApplyModdedAdvance(pawn, wager, viewer, targetSkillRecord, steps: 1, capAtBurning: false, critical: false);

            var result = new PassionResult();

            if (targetSkillRecord.passion == Passion.Major)
            {
                result.message = "RICS.PASSION.TargetedAlreadyMajorSuccess".Translate(targetSkillRecord.def.LabelCap);
                result.success = true;
                result.alreadyCharged = true;
                return result;
            }
            else if (targetSkillRecord.passion == Passion.Minor)
            {
                targetSkillRecord.passion = Passion.Major;
                result.message = "RICS.PASSION.TargetedUpgradeToMajor".Translate(pawn.Name.ToString(), targetSkillRecord.def.LabelCap);
                result.success = true;
            }
            else
            {
                targetSkillRecord.passion = Passion.Minor;
                result.message = "RICS.PASSION.TargetedGainMinor".Translate(pawn.Name.ToString(), targetSkillRecord.def.LabelCap);
                result.success = true;
            }

            result.alreadyCharged = true;
            viewer.TakeCoins(wager);
            return result;
        }

        private static PassionResult HandleTargetedCriticalFailure(Pawn pawn, int wager, Viewer viewer, SkillRecord targetSkillRecord)
        {
            var result = new PassionResult();
            var rand = new Random();
            var ps = GetPassionSettings();

            if (rand.NextDouble() < ps.GetCustom<float>("targetedCritFailAffectTargetChance", 0.7f))
            {
                if (PassionCompat.IsApathy(targetSkillRecord.passion))
                    return FinishWithUselessOrLaugh(pawn, wager, viewer, targeted: true);

                if (targetSkillRecord.passion != Passion.None)
                {
                    var lostPassionLevel = PassionLossName(targetSkillRecord.passion);
                    SetPassion(targetSkillRecord, Passion.None);
                    result.message = "RICS.PASSION.TargetedCritFailLose".Translate(pawn.Name.ToString(), lostPassionLevel, targetSkillRecord.def.LabelCap);
                }
                else
                {
                    var uselessSkills = GetUselessSkills(pawn);
                    if (uselessSkills.Count > 0)
                    {
                        var wrongSkill = uselessSkills[rand.Next(uselessSkills.Count)];
                        var wrongSkillRecord = pawn.skills.GetSkill(wrongSkill);

                        if (wrongSkillRecord != null && wrongSkillRecord.passion == Passion.None)
                        {
                            SetPassion(wrongSkillRecord, Passion.Minor);
                            result.message = "RICS.PASSION.TargetedCritFailGainUseless".Translate(pawn.Name.ToString(), wrongSkill.LabelCap);
                        }
                        else
                        {
                            result.message = "RICS.PASSION.TargetedCritFailLaugh".Translate(wager);
                        }
                    }
                    else
                    {
                        result.message = "RICS.PASSION.TargetedCritFailBackfire".Translate(wager);
                    }
                }
            }
            else
            {
                var losers = pawn.skills.skills
                    .Where(s => s != null && s.passion != Passion.None && !PassionCompat.IsApathy(s.passion) && !s.TotallyDisabled)
                    .ToList();
                if (losers.Count > 0)
                {
                    var randomSkill = losers[rand.Next(losers.Count)];
                    var lostPassionLevel = PassionLossName(randomSkill.passion);
                    SetPassion(randomSkill, Passion.None);
                    result.message = "RICS.PASSION.TargetedCritFailRandomLose".Translate(pawn.Name.ToString(), lostPassionLevel, randomSkill.def.LabelCap);
                }
                else if (PassionCompat.IsApathy(targetSkillRecord.passion)
                         || pawn.skills.skills.Any(s => s != null && PassionCompat.IsApathy(s.passion)))
                {
                    return FinishWithUselessOrLaugh(pawn, wager, viewer, targeted: true);
                }
                else
                {
                    result.message = "RICS.PASSION.TargetedCritFailRandomBackfire".Translate(wager);
                }
            }

            result.success = false;
            result.alreadyCharged = true;
            viewer.TakeCoins(wager);
            return result;
        }

        private static PassionResult HandleTargetedCriticalSuccess(Pawn pawn, int wager, Viewer viewer, SkillRecord skill)
        {
            if (PassionCompat.IsActive)
                return ApplyModdedAdvance(pawn, wager, viewer, skill, steps: 2, capAtBurning: true, critical: true);

            var result = new PassionResult();

            if (skill.passion == Passion.Major)
            {
                result.message = "RICS.PASSION.TargetedCritSuccessAlreadyMajor".Translate(skill.def.LabelCap);
                result.success = true;
                result.alreadyCharged = true;
                return result;
            }

            return ApplyCriticalTwoFlames(pawn, wager, viewer, skill, skill.passion == Passion.Minor);
        }

        /// <summary>
        /// Critical success always lands on two flames. A skill with one flame is told it already had one.
        /// </summary>
        private static PassionResult ApplyCriticalTwoFlames(Pawn pawn, int wager, Viewer viewer, SkillRecord skill, bool hadOneFlame)
        {
            var result = new PassionResult();
            SetPassion(skill, Passion.Major);
            result.message = hadOneFlame
                ? "RICS.PASSION.CritSuccessHadFlame".Translate(pawn.Name.ToString(), skill.def.LabelCap)
                : "RICS.PASSION.CritSuccessGainNew".Translate(pawn.Name.ToString(), skill.def.LabelCap);
            result.success = true;
            result.alreadyCharged = true;
            viewer.TakeCoins(wager);
            return result;
        }

        private static double CalculateSuccessChance(int wager)
        {
            var ps = GetPassionSettings();
            double baseChance = ps.GetCustom<float>("basePassionSuccessChance", 15.0f);
            double wagerBonus = Math.Min((wager / 100.0) * ps.GetCustom<float>("passionWagerBonusPer100", 1.0f), ps.GetCustom<float>("maxPassionWagerBonus", 30.0f));

            return Math.Min(baseChance + wagerBonus, ps.GetCustom<float>("maxPassionSuccessChance", 60.0f));
        }

        private static PassionResult HandleCriticalSuccess(Pawn pawn, int wager, Viewer viewer,
            List<SkillRecord> currentPassions, List<SkillDef> availableSkills)
        {
            if (PassionCompat.IsActive)
                return HandleCriticalSuccessModded(pawn, wager, viewer, currentPassions, availableSkills);

            var result = new PassionResult();
            var rand = new Random();
            var ps = GetPassionSettings();

            var minorPassions = currentPassions.Where(p => p.passion == Passion.Minor).ToList();
            var emptySkills = availableSkills.Where(def =>
            {
                var record = pawn.skills.GetSkill(def);
                return record != null && record.passion == Passion.None;
            }).ToList();

            // Upgrade an existing flame, or grant two flames on an empty skill. Never touch a skill already at two.
            bool preferUpgrade = minorPassions.Count > 0 && emptySkills.Count > 0
                ? rand.NextDouble() < ps.GetCustom<float>("critSuccessUpgradeVsNewChance", 0.5f)
                : minorPassions.Count > 0;

            if (preferUpgrade && minorPassions.Count > 0)
            {
                var skillToUpgrade = minorPassions[rand.Next(minorPassions.Count)];
                return ApplyCriticalTwoFlames(pawn, wager, viewer, skillToUpgrade, hadOneFlame: true);
            }

            if (emptySkills.Count > 0)
            {
                var newSkillDef = emptySkills[rand.Next(emptySkills.Count)];
                var newSkill = pawn.skills.GetSkill(newSkillDef);
                return ApplyCriticalTwoFlames(pawn, wager, viewer, newSkill, hadOneFlame: false);
            }

            result.message = "RICS.PASSION.CritSuccessAllMajor".Translate();
            result.success = true;
            result.alreadyCharged = true;
            return result;
        }

        private static PassionResult HandleCriticalFailure(Pawn pawn, int wager, Viewer viewer,
            List<SkillRecord> currentPassions, List<SkillDef> availableSkills)
        {
            var result = new PassionResult();
            var rand = new Random();
            var ps = GetPassionSettings();

            var losers = currentPassions.Where(s => !PassionCompat.IsApathy(s.passion)).ToList();
            bool onlyApathy = currentPassions.Count > 0 && losers.Count == 0;
            if (!onlyApathy && losers.Count > 0 && rand.NextDouble() < ps.GetCustom<float>("critFailLoseVsWrongChance", 0.6f))
            {
                var skillToLose = losers[rand.Next(losers.Count)];
                var lostPassionLevel = PassionCompat.IsActive
                    ? PassionCompat.Label(skillToLose.passion)
                    : skillToLose.passion == Passion.Major ? "🔥🔥" : "🔥";
                SetPassion(skillToLose, Passion.None);

                result.message = "RICS.PASSION.CritFailLose".Translate(pawn.Name.ToString(), lostPassionLevel, skillToLose.def.LabelCap);
            }
            else if (onlyApathy)
            {
                return FinishWithUselessOrLaugh(pawn, wager, viewer, targeted: false);
            }
            else
            {
                var uselessSkills = availableSkills.Where(s => IsUselessSkill(s)).ToList();
                if (uselessSkills.Count == 0)
                    uselessSkills = availableSkills;

                var wrongSkillDef = uselessSkills[rand.Next(uselessSkills.Count)];
                var wrongSkill = pawn.skills.GetSkill(wrongSkillDef);

                if (wrongSkill != null && wrongSkill.passion == Passion.None)
                {
                    SetPassion(wrongSkill, Passion.Minor);
                    result.message = "RICS.PASSION.CritFailGainUseless".Translate(pawn.Name.ToString(), wrongSkillDef.LabelCap);
                }
                else
                {
                    result.message = "RICS.PASSION.CritFailLaugh".Translate(wager);
                }
            }

            result.success = false;
            result.alreadyCharged = true;
            viewer.TakeCoins(wager);
            return result;
        }

        private static PassionResult HandleSuccess(Pawn pawn, int wager, Viewer viewer,
            List<SkillRecord> currentPassions, List<SkillDef> availableSkills)
        {
            if (PassionCompat.IsActive)
                return HandleSuccessModded(pawn, wager, viewer, currentPassions, availableSkills);

            var result = new PassionResult();

            if (currentPassions.Count > 0)
            {
                var minorPassions = currentPassions.Where(p => p.passion == Passion.Minor).ToList();
                if (minorPassions.Count > 0)
                {
                    var skillToUpgrade = minorPassions[new Random().Next(minorPassions.Count)];
                    SetPassion(skillToUpgrade, Passion.Major);

                    result.message = "RICS.PASSION.SuccessUpgrade".Translate(pawn.Name.ToString(), skillToUpgrade.def.LabelCap);
                    result.success = true;
                }
                else
                {
                    result.message = "RICS.PASSION.SuccessAllMajor".Translate();
                    result.success = true;
                    result.alreadyCharged = true;
                    return result;
                }
            }
            else
            {
                var newSkillDef = availableSkills[new Random().Next(availableSkills.Count)];
                var newSkill = pawn.skills.GetSkill(newSkillDef);
                SetPassion(newSkill, Passion.Minor);
                
                result.message = "RICS.PASSION.SuccessGainFirst".Translate(pawn.Name.ToString(), newSkillDef.LabelCap);
                result.success = true;
            }

            result.alreadyCharged = true;
            viewer.TakeCoins(wager);
            return result;
        }

        private static List<SkillRecord> GetPawnPassions(Pawn pawn)
        {
            return pawn.skills.skills
                .Where(s => s != null && !s.TotallyDisabled && s.passion != Passion.None)
                .ToList();
        }

        private static List<SkillDef> GetSkillsWithPassionPotential(Pawn pawn)
        {
            var allSkills = DefDatabase<SkillDef>.AllDefs.ToList();
            return allSkills.Where(s =>
            {
                SkillRecord record = pawn.skills.GetSkill(s);
                return record != null && !record.TotallyDisabled;
            }).ToList();
        }

        private static bool IsUselessSkill(SkillDef skill)
        {
            var uselessSkillIds = new[] { "Artistic", "Intellectual", "Social" };
            return uselessSkillIds.Contains(skill.defName);
        }

        private static List<SkillDef> GetUselessSkills(Pawn pawn)
        {
            var uselessSkillIds = new[] { "Artistic", "Intellectual", "Social", "Animals" };

            return pawn.skills.skills
                .Where(s => s != null && s.def != null && !s.TotallyDisabled && uselessSkillIds.Contains(s.def.defName) && s.passion == Passion.None)
                .Select(s => s.def)
                .ToList();
        }

        /// <summary>
        /// One VSE step on a normal success. A critical success takes two steps, then one more
        /// when that lands on burning, which is VSE critical.
        /// </summary>
        private static PassionResult ApplyModdedAdvance(Pawn pawn, int wager, Viewer viewer, SkillRecord skill,
            int steps, bool capAtBurning, bool critical)
        {
            var result = new PassionResult();
            string skillLabel = skill?.def != null ? skill.def.LabelCap.ToString() : "skill";
            if (skill?.def == null || !PassionCompat.TryAdvance(skill.passion, steps, capAtBurning, out Passion next))
            {
                result.message = critical
                    ? "RICS.PASSION.CritAlreadyMax".Translate(skillLabel)
                    : "RICS.PASSION.AlreadyMax".Translate(skillLabel);
                result.success = true;
                result.alreadyCharged = true;
                return result;
            }

            // A critical success that lands on burning (two flames) takes the next VSE step. That step is critical.
            if (critical && next == Passion.Major && PassionCompat.TryAdvance(next, 1, false, out Passion top))
                next = top;

            SetPassion(skill, next);
            string passionLabel = PassionCompat.Label(next);
            result.message = critical
                ? "RICS.PASSION.CritPassionNow".Translate(pawn.Name.ToString(), skill.def.LabelCap, passionLabel)
                : "RICS.PASSION.PassionNow".Translate(pawn.Name.ToString(), skill.def.LabelCap, passionLabel);
            result.success = true;
            result.alreadyCharged = true;
            viewer.TakeCoins(wager);
            return result;
        }

        private static PassionResult HandleSuccessModded(Pawn pawn, int wager, Viewer viewer,
            List<SkillRecord> currentPassions, List<SkillDef> availableSkills)
        {
            if (currentPassions.Count > 0)
            {
                var stepable = currentPassions
                    .Where(s => PassionCompat.TryAdvance(s.passion, 1, false, out _))
                    .ToList();
                if (stepable.Count == 0)
                    return RefundMax(critical: false);

                var skill = stepable[new Random().Next(stepable.Count)];
                return ApplyModdedAdvance(pawn, wager, viewer, skill, steps: 1, capAtBurning: false, critical: false);
            }

            var empty = EmptySkills(pawn, availableSkills, steps: 1, capAtBurning: false);
            if (empty.Count == 0)
                return RefundMax(critical: false);

            var grant = empty[new Random().Next(empty.Count)];
            return ApplyModdedAdvance(pawn, wager, viewer, grant, steps: 1, capAtBurning: false, critical: false);
        }

        private static PassionResult HandleCriticalSuccessModded(Pawn pawn, int wager, Viewer viewer,
            List<SkillRecord> currentPassions, List<SkillDef> availableSkills)
        {
            var rand = new Random();
            var ps = GetPassionSettings();
            var upgrade = currentPassions
                .Where(s => PassionCompat.TryAdvance(s.passion, 2, true, out _))
                .ToList();
            var empty = EmptySkills(pawn, availableSkills, steps: 2, capAtBurning: true);

            bool preferUpgrade = upgrade.Count > 0 && empty.Count > 0
                ? rand.NextDouble() < ps.GetCustom<float>("critSuccessUpgradeVsNewChance", 0.5f)
                : upgrade.Count > 0;

            if (preferUpgrade && upgrade.Count > 0)
                return ApplyModdedAdvance(pawn, wager, viewer, upgrade[rand.Next(upgrade.Count)], steps: 2, capAtBurning: true, critical: true);
            if (empty.Count > 0)
                return ApplyModdedAdvance(pawn, wager, viewer, empty[rand.Next(empty.Count)], steps: 2, capAtBurning: true, critical: true);
            if (upgrade.Count > 0)
                return ApplyModdedAdvance(pawn, wager, viewer, upgrade[rand.Next(upgrade.Count)], steps: 2, capAtBurning: true, critical: true);

            return RefundMax(critical: true);
        }

        private static List<SkillRecord> EmptySkills(Pawn pawn, List<SkillDef> availableSkills, int steps, bool capAtBurning)
        {
            var empty = new List<SkillRecord>();
            foreach (SkillDef def in availableSkills)
            {
                SkillRecord record = pawn.skills.GetSkill(def);
                if (record != null && record.passion == Passion.None && PassionCompat.TryAdvance(record.passion, steps, capAtBurning, out _))
                    empty.Add(record);
            }

            return empty;
        }

        private static PassionResult RefundMax(bool critical)
        {
            return new PassionResult
            {
                message = critical
                    ? "RICS.PASSION.CritAllAtMax".Translate()
                    : "RICS.PASSION.AllAtMax".Translate(),
                success = true,
                alreadyCharged = true
            };
        }

        /// <summary>
        /// Crit-fail fallback when there is no passion that can be removed. Apathy is one of those cases.
        /// Always returns a chat line. The wager is still spent, same as the other crit-fail results.
        /// </summary>
        private static PassionResult FinishWithUselessOrLaugh(Pawn pawn, int wager, Viewer viewer, bool targeted)
        {
            var result = new PassionResult();
            var rand = new Random();
            var useless = GetUselessSkills(pawn);

            if (useless.Count > 0)
            {
                SkillDef wrong = useless[rand.Next(useless.Count)];
                SkillRecord record = pawn.skills?.GetSkill(wrong);
                if (record != null && !record.TotallyDisabled && record.passion == Passion.None)
                {
                    SetPassion(record, Passion.Minor);
                    result.message = targeted
                        ? "RICS.PASSION.TargetedCritFailGainUseless".Translate(pawn.Name.ToString(), wrong.LabelCap)
                        : "RICS.PASSION.CritFailGainUseless".Translate(pawn.Name.ToString(), wrong.LabelCap);
                    result.success = false;
                    result.alreadyCharged = true;
                    viewer.TakeCoins(wager);
                    return result;
                }
            }

            result.message = targeted
                ? "RICS.PASSION.TargetedCritFailLaugh".Translate(wager)
                : "RICS.PASSION.CritFailLaugh".Translate(wager);
            result.success = false;
            result.alreadyCharged = true;
            viewer.TakeCoins(wager);
            return result;
        }

        private static string PassionLossName(Passion passion)
        {
            if (PassionCompat.IsActive)
                return PassionCompat.Label(passion);
            return passion == Passion.Major ? "major" : "minor";
        }

        private static void SetPassion(SkillRecord skill, Passion passion)
        {
            if (skill == null || skill.passion == passion)
                return;
            skill.passion = passion;
            PassionCompat.ClearLearnCache();
        }
    }
}