// File: PassionCommandhandler.cs
//
// Copyright (c) Captolamia
// This file is part of CAP Chat Interactive (RICS).
// Licensed under the GNU Affero General Public License v3.0 or later.
// See LICENSE.txt in the project root for full license text.
//
// !passion [list] | !passion <wager> [skill] — gamble for skill passion
using _CAP__Chat_Interactive.Command.CommandHelpers;
using RimWorld;
using System;
using System.Collections.Generic;
using System.Linq;
using Verse;

namespace CAP_ChatInteractive.Commands.ViewerCommands
{
    internal static class PassionCommandhandler
    {
        private const string ReturnDivider = " | ";

        internal static string HandlePassionCommand(ChatMessageWrapper messageWrapper, string[] args)
        {
            try
            {
                var viewer = Viewers.GetViewer(messageWrapper);
                if (viewer == null)
                    return "RICS.PASSION.ViewerNotFound".Translate();

                Verse.Pawn pawn = PawnItemHelper.GetViewerPawn(messageWrapper);
                if (pawn == null)
                    return "RICS.PASSION.NoAssignedPawn".Translate();

                if (pawn.Destroyed || pawn.Dead)
                {
                    var deathInfo = GameComponent_PawnAssignmentManager.GetPawnDeathInfo(pawn);
                    return "RICS.PASSION.PawnDead".Translate()
                           + ReturnDivider
                           + "RICS.Return.PawnDeadReason".Translate(deathInfo.ToString());
                }

                args = args ?? Array.Empty<string>();

                if (args.Length > 0 && args[0].Equals("list", StringComparison.OrdinalIgnoreCase))
                    return ListPawnPassions(pawn);

                if (args.Length == 0)
                    return "RICS.PASSION.Usage".Translate();

                // !passion <wager> <skill> OR !passion <skill> <wager> OR !passion <wager>
                if (!TryParseWagerAndSkill(args, out int? wager, out SkillDef targetSkill, out string parseError))
                    return parseError;

                int finalWager = wager.Value;

                var cmdSettings = CommandSettingsManager.GetSettings("passion");
                int minW = cmdSettings.GetCustom("minPassionWager", 500);
                int maxW = cmdSettings.GetCustom("maxPassionWager", 1000);

                if (finalWager < minW)
                    return "RICS.PASSION.MinWager".Translate(minW);

                if (finalWager > maxW)
                    return "RICS.PASSION.MaxWager".Translate(maxW);

                if (pawn.skills == null)
                    return "RICS.PASSION.NoSkillsForPassion".Translate();

                if (targetSkill != null)
                {
                    SkillRecord record = pawn.skills.GetSkill(targetSkill);
                    if (record == null)
                        return "RICS.PASSION.NoSkill".Translate(targetSkill.LabelCap);
                    if (record.TotallyDisabled)
                        return "RICS.PASSION.SkillDisabled".Translate(pawn.Name?.ToString() ?? "pawn", targetSkill.LabelCap);
                }

                if (viewer.Coins < finalWager)
                    return "RICS.PASSION.NotEnoughCoins".Translate(viewer.Coins, finalWager);

                var result = PassionSystem.GambleForPassion(pawn, finalWager, viewer, targetSkill);

                if (!result.alreadyCharged)
                    viewer.TakeCoins(finalWager);

                Viewers.SaveViewers();
                return result.message;
            }
            catch (Exception ex)
            {
                Logger.Error($"[Passion] Error in passion command: {ex}");
                return "RICS.PASSION.GeneralError".Translate();
            }
        }

        private static string ListPawnPassions(Verse.Pawn pawn)
        {
            try
            {
                if (pawn?.skills?.skills == null)
                    return "RICS.PASSION.ListNoPassions".Translate(pawn?.Name?.ToString() ?? "pawn");

                var passionSkills = new List<string>();
                foreach (var skill in pawn.skills.skills)
                {
                    if (skill?.passion != RimWorld.Passion.None && skill.def != null)
                    {
                        string mark = PassionCompat.Mark(skill.passion) ?? GetPassionEmoji(skill.passion);
                        passionSkills.Add($"{skill.def.LabelCap}{mark}");
                    }
                }

                if (!passionSkills.Any())
                    return "RICS.PASSION.ListNoPassions".Translate(pawn.Name.ToString());

                passionSkills.Sort();
                return "RICS.PASSION.ListPassions".Translate(pawn.Name.ToString(), string.Join(", ", passionSkills));
            }
            catch (Exception ex)
            {
                Logger.Error($"[Passion] Error listing passions: {ex}");
                return "RICS.PASSION.ListError".Translate(pawn?.Name?.ToString() ?? "pawn");
            }
        }

        private static string GetPassionEmoji(RimWorld.Passion passion)
        {
            return passion switch
            {
                RimWorld.Passion.Major => " 🔥🔥",
                RimWorld.Passion.Minor => " 🔥",
                _ => ""
            };
        }

        private static bool TryParseSkill(string skillName, out SkillDef skillDef)
        {
            skillDef = DefDatabase<SkillDef>.AllDefs.FirstOrDefault(s =>
                s.defName.Equals(skillName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(s.label, skillName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(s.skillLabel, skillName, StringComparison.OrdinalIgnoreCase) ||
                s.LabelCap.ToString().Equals(skillName, StringComparison.OrdinalIgnoreCase));
            return skillDef != null;
        }

        /// <summary>
        /// Supports !passion 500, !passion 500 melee, and !passion melee 500.
        /// Extra words are one skill name. An unknown name or an expertise name does not start a wager.
        /// </summary>
        private static bool TryParseWagerAndSkill(string[] args, out int? wager, out SkillDef skill, out string error)
        {
            wager = null;
            skill = null;
            error = null;
            var words = new List<string>();
            int numbers = 0;

            foreach (string arg in args)
            {
                if (int.TryParse(arg, out int num) && num > 0)
                {
                    numbers++;
                    if (wager == null)
                        wager = num;
                }
                else
                {
                    words.Add(arg);
                }
            }

            if (wager == null || numbers > 1)
            {
                error = "RICS.PASSION.Usage".Translate();
                return false;
            }

            if (words.Count == 0)
                return true;

            string phrase = string.Join(" ", words);
            if (TryParseSkill(phrase, out skill))
                return true;

            if (PassionCompat.TryFindExpertise(phrase, out string expertise, out string parentSkill))
            {
                error = "RICS.PASSION.ExpertiseNotSkill".Translate(expertise, parentSkill);
                return false;
            }

            error = "RICS.PASSION.UnknownSkill".Translate(phrase);
            return false;
        }
    }
}
