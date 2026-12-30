using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using RimWorld;
using Verse;

namespace NeighborColonies
{
    /// <summary>
    /// Health, relations and standing of a pawn. Conditions and relations are recreated, because the game shows them in its own tabs.
    /// Ideoligion, role and title stay text: the game keeps those in the player's own world and save.
    /// </summary>
    public static class PawnDetails
    {
        private const int MaxPerPawn = 300;
        // The public setters check whether the pawn should die or drop its things, send letters, and so on.
        private static readonly FieldInfo severity = Field(typeof(Hediff), "severityInt");
        private static readonly FieldInfo pain = Field(typeof(HediffComp_GetsPermanent), "painCategory");
        private static readonly FieldInfo state = Field(typeof(Pawn_HealthTracker), "healthState");
        private static readonly FieldInfo ideo = Field(typeof(Pawn_IdeoTracker), "ideo");
        private static readonly FieldInfo weaponName = Field(typeof(CompGeneratedNames), "name");
        private static readonly FieldInfo uniqueName = Field(typeof(CompUniqueWeapon), "name");
        private static readonly FieldInfo uniqueColor = Field(typeof(CompUniqueWeapon), "color");

        private static FieldInfo Field(Type type, string name) =>
            type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public) ?? throw new MissingFieldException(type.Name, name);

        // ---------------------------------------------------------------- saving

        public static void Capture(Pawn pawn, PawnData data)
        {
            data.Health = CaptureHealth(pawn);
            data.Downed = pawn.Downed;
            if (!data.Humanlike) return;
            data.Incapable = (int)pawn.CombinedDisabledWorkTags;
            data.Abilities = pawn.abilities?.abilities.Select(a => Vanilla.Name(a.def)).Where(n => n != null).ToList();
            data.Slave = pawn.IsSlave;
            if (pawn.IsMutant) data.Mutant = Vanilla.Name(pawn.mutant.Def);
            data.Title = Vanilla.Name(pawn.royalty?.MostSeniorTitle?.def);
            if (!ModsConfig.IdeologyActive || pawn.Ideo == null || Find.IdeoManager.classicMode) return;
            data.Ideo = Names.OneLine(pawn.Ideo.name);
            Precept_Role role = pawn.Ideo.GetRole(pawn);
            if (role != null) data.Role = Names.OneLine(role.LabelForPawn(pawn));
        }

        private static List<HediffData> CaptureHealth(Pawn pawn)
        {
            List<Hediff> all = pawn.health.hediffSet.hediffs;
            var moddedParts = all.Where(h => h is Hediff_AddedPart && !Vanilla.Is(h.def)).Select(h => h.Part).ToHashSet();
            var result = new List<HediffData>();
            foreach (Hediff h in all)
            {
                // What the owner has not found out yet stays out as well. Lost parts are needed even where the game hides them.
                if (!(h.Visible || h is Hediff_MissingPart || h is Hediff_Implant) || NeedsOthers(h.def) || !Vanilla.Is(h.def)) continue;
                // Without its modded replacement, a limb is shown as healthy and not as lost.
                if (h is Hediff_MissingPart && Above(h.Part).Any(moddedParts.Contains)) continue;
                var data = new HediffData { Def = h.def.defName, Severity = h.Severity, Age = h.ageTicks };
                if (h.Part != null)
                {
                    data.Part = h.Part.def.defName;
                    data.PartIndex = h.Part.Index;
                }
                if (h is Hediff_Level level) data.Level = level.level;
                if (h is Hediff_ChemicalDependency dependency) data.Chemical = Vanilla.Name(dependency.chemical);
                if (h is Hediff_MissingPart missing)
                {
                    data.Fresh = missing.IsFresh;
                    data.LastInjury = Vanilla.Name(missing.lastInjury);
                }
                var permanent = h.TryGetComp<HediffComp_GetsPermanent>();
                if (permanent != null && permanent.IsPermanent)
                {
                    data.Permanent = true;
                    data.Pain = (int)permanent.PainCategory;
                }
                var tended = h.TryGetComp<HediffComp_TendDuration>();
                if (tended != null && tended.IsTended)
                {
                    data.TendTicks = tended.tendTicksLeft;
                    data.TendQuality = tended.tendQuality;
                }
                result.Add(data);
            }
            return result;
        }

        private static IEnumerable<BodyPartRecord> Above(BodyPartRecord part)
        {
            for (; part != null; part = part.parent) yield return part;
        }

        /// <summary>Conditions that are tied to another creature or act on their own.</summary>
        private static bool NeedsOthers(HediffDef def) =>
            typeof(HediffWithTarget).IsAssignableFrom(def.hediffClass) || typeof(Hediff_PsychicBondTorn).IsAssignableFrom(def.hediffClass)
            || typeof(Hediff_MetalhorrorImplant).IsAssignableFrom(def.hediffClass) || typeof(Hediff_Shambler).IsAssignableFrom(def.hediffClass);

        /// <summary>Relations between the pawns of the snapshot. Relatives elsewhere are left out.</summary>
        public static void CaptureRelations(List<Pawn> pawns, List<PawnData> datas)
        {
            var indexOf = new Dictionary<Pawn, int>();
            for (int i = 0; i < pawns.Count; i++) indexOf[pawns[i]] = i;
            for (int i = 0; i < pawns.Count; i++)
            {
                Pawn_RelationsTracker tracker = pawns[i].relations;
                if (tracker == null) continue;
                var found = tracker.DirectRelations.Where(r => indexOf.ContainsKey(r.otherPawn) && IsWanted(r.def))
                    .Select(r => new RelationData { Def = r.def.defName, Other = indexOf[r.otherPawn], Direct = true }).ToList();
                if (datas[i].Humanlike)
                {
                    // Siblings, for example, are only known through their parents, who may not be here.
                    foreach (Pawn other in tracker.RelatedPawns.Where(indexOf.ContainsKey))
                    {
                        found.AddRange(pawns[i].GetRelations(other).Where(d => d.implied && IsWanted(d))
                            .Select(d => new RelationData { Def = d.defName, Other = indexOf[other] }));
                    }
                }
                if (found.Count > 0) datas[i].Relations = found.Take(MaxPerPawn).ToList();
            }
        }

        /// <summary>The link between a mechanitor and a mech is a working one: the game would let it claim bandwidth.</summary>
        private static bool IsWanted(PawnRelationDef def) => Vanilla.Is(def) && def != PawnRelationDefOf.Overseer;

        public static ThingData CaptureGear(Thing thing, ThingData data)
        {
            if (data == null) return null;
            if (thing.def.useHitPoints && thing.HitPoints < thing.MaxHitPoints) data.Condition = (float)thing.HitPoints / thing.MaxHitPoints;
            if (thing is Apparel apparel) data.Tainted = apparel.WornByCorpse;
            CompBladelinkWeapon persona = thing.TryGetComp<CompBladelinkWeapon>();
            CompUniqueWeapon unique = thing.TryGetComp<CompUniqueWeapon>();
            data.WeaponTraits = (persona?.TraitsListForReading ?? unique?.TraitsListForReading)?.Select(t => Vanilla.Name(t)).Where(n => n != null).ToList();
            data.Name = unique != null ? (string)uniqueName.GetValue(unique) : thing.TryGetComp<CompGeneratedNames>()?.Name;
            if (data.Name != null) data.Name = Names.OneLine(data.Name);
            if (unique != null) data.WeaponColor = Vanilla.Name((ColorDef)uniqueColor.GetValue(unique));
            return data;
        }

        // ---------------------------------------------------------------- recreating

        /// <summary>Whether this game lacks something the people of the snapshot have, for example because of a missing DLC.</summary>
        public static bool AnyMissing(IEnumerable<PawnData> pawns)
        {
            bool Gone<T>(string name) where T : Def => !string.IsNullOrEmpty(name) && Vanilla.Find<T>(name) == null;
            bool GoneAny<T>(IEnumerable<string> names) where T : Def => names != null && names.Any(Gone<T>);
            bool GoneThing(ThingData t) => t != null && (Gone<ThingDef>(t.Def) || GoneAny<WeaponTraitDef>(t.WeaponTraits));
            return pawns.Any(p => p != null && (GoneAny<HediffDef>(p.Health?.Select(h => h?.Def))
                || p.Humanlike && (GoneAny<TraitDef>(p.Traits?.Select(t => t?.Def)) || GoneAny<GeneDef>(p.Endogenes) || GoneAny<GeneDef>(p.Xenogenes)
                    || GoneAny<AbilityDef>(p.Abilities) || (p.Apparel?.Any(GoneThing) ?? false) || GoneThing(p.Weapon)
                    || Gone<HairDef>(p.Hair) || Gone<HeadTypeDef>(p.Head) || Gone<BodyTypeDef>(p.Body) || Gone<FurDef>(p.Fur) || Gone<BeardDef>(p.Beard)
                    || Gone<BackstoryDef>(p.Childhood) || Gone<BackstoryDef>(p.Adulthood) || Gone<RoyalTitleDef>(p.Title) || Gone<MutantDef>(p.Mutant))));
        }

        /// <summary>Whatever the request says, the game gives new people an ideoligion of the visitor's own world.</summary>
        public static void ForgetIdeo(Pawn pawn)
        {
            if (pawn.ideo != null) ideo.SetValue(pawn.ideo, null);
        }

        public static void ApplyGear(Thing thing, ThingData data)
        {
            if (data.Condition is float condition && thing.def.useHitPoints)
                thing.HitPoints = Math.Max(1, Math.Min(thing.MaxHitPoints, (int)Math.Round(thing.MaxHitPoints * condition)));
            if (thing is Apparel apparel) apparel.WornByCorpse = data.Tainted;
            CompBladelinkWeapon persona = thing.TryGetComp<CompBladelinkWeapon>();
            CompUniqueWeapon unique = thing.TryGetComp<CompUniqueWeapon>();
            List<WeaponTraitDef> traits = persona?.TraitsListForReading ?? unique?.TraitsListForReading;
            if (traits != null && data.WeaponTraits != null)
            {
                traits.Clear();
                traits.AddRange(data.WeaponTraits.Take(20).Select(Vanilla.Find<WeaponTraitDef>).Where(t => t != null).Distinct());
            }
            if (unique != null)
            {
                uniqueColor.SetValue(unique, Vanilla.Find<ColorDef>(data.WeaponColor) ?? uniqueColor.GetValue(unique));
                if (data.Name != null) uniqueName.SetValue(unique, Names.OneLine(data.Name));
                unique.Setup(true);
            }
            else if (data.Name != null && thing.TryGetComp<CompGeneratedNames>() is CompGeneratedNames named) weaponName.SetValue(named, Names.OneLine(data.Name));
        }

        /// <summary>
        /// Puts the conditions straight into the list. The usual way would add what is already in the snapshot, such as the parts
        /// lost with a limb, and could kill the copy on the spot. Nothing on a visited map gets better or worse.
        /// </summary>
        public static void ApplyHealth(Pawn pawn, PawnData data)
        {
            // Files from older versions of the mod say nothing about health.
            if (data.Health == null) return;
            List<Hediff> list = pawn.health.hediffSet.hediffs;
            list.Clear();
            List<BodyPartRecord> parts = pawn.RaceProps.body.AllParts;
            foreach (HediffData d in data.Health.Where(d => d != null).Take(MaxPerPawn))
            {
                HediffDef def = Vanilla.Find<HediffDef>(d.Def);
                if (def == null || NeedsOthers(def)) continue;
                BodyPartRecord part = null;
                if (d.Part != null)
                {
                    part = d.PartIndex >= 0 && d.PartIndex < parts.Count && parts[d.PartIndex].def.defName == d.Part
                        ? parts[d.PartIndex] : parts.FirstOrDefault(p => p.def.defName == d.Part);
                    if (part == null) continue;
                }
                if (part == null && (typeof(Hediff_MissingPart).IsAssignableFrom(def.hediffClass) || typeof(Hediff_Level).IsAssignableFrom(def.hediffClass)
                    || typeof(Hediff_Injury).IsAssignableFrom(def.hediffClass) || typeof(Hediff_AddedPart).IsAssignableFrom(def.hediffClass))) continue;
                try
                {
                    list.Add(Make(pawn, def, part, d));
                }
                catch (Exception e)
                {
                    Log.Warning("[NeighborColonies] Left out " + d.Def + ": " + e.Message);
                }
            }
            pawn.health.hediffSet.DirtyCache();
            foreach (Hediff h in list.ToList())
            {
                if (Works(h)) continue;
                list.Remove(h);
                pawn.health.hediffSet.DirtyCache();
            }
            pawn.needs?.AddOrRemoveNeedsAsAppropriate();
        }

        private static Hediff Make(Pawn pawn, HediffDef def, BodyPartRecord part, HediffData d)
        {
            Hediff h = HediffMaker.MakeHediff(def, pawn, part);
            h.ageTicks = Math.Max(0, d.Age);
            severity.SetValue(h, Math.Max(def.minSeverity, Math.Min(def.maxSeverity, d.Severity)));
            if (h is Hediff_Level level) level.level = Math.Max(1, Math.Min((int)Math.Min(def.maxSeverity, 100f), d.Level));
            if (h is Hediff_ChemicalDependency dependency) dependency.chemical = Vanilla.Find<ChemicalDef>(d.Chemical);
            if (h is Hediff_MissingPart missing)
            {
                missing.lastInjury = Vanilla.Find<HediffDef>(d.LastInjury);
                if (missing.lastInjury?.injuryProps == null) missing.lastInjury = null;
                missing.IsFresh = d.Fresh;
            }
            if (d.Permanent && h.TryGetComp<HediffComp_GetsPermanent>() is HediffComp_GetsPermanent permanent)
            {
                permanent.isPermanentInt = true;
                pain.SetValue(permanent, Enum.IsDefined(typeof(PainCategory), d.Pain) ? (PainCategory)d.Pain : PainCategory.Painless);
            }
            if (d.TendTicks != 0 && h.TryGetComp<HediffComp_TendDuration>() is HediffComp_TendDuration tended)
            {
                tended.tendTicksLeft = d.TendTicks;
                tended.tendQuality = Math.Max(0f, Math.Min(2f, d.TendQuality));
            }
            return h;
        }

        /// <summary>Asks for everything the health tab shows, so that an odd condition cannot break it later.</summary>
        private static bool Works(Hediff h)
        {
            try
            {
                _ = h.LabelCap + h.TipStringExtra + h.Description;
                _ = h.CurStage;
                _ = h.Visible;
                _ = h.PainOffset + h.BleedRate + h.SummaryHealthPercentImpact;
                return true;
            }
            catch (Exception e)
            {
                Log.Warning("[NeighborColonies] Left out " + h.def.defName + ": " + e.Message);
                return false;
            }
        }

        public static void ApplyAbilities(Pawn pawn, PawnData data)
        {
            foreach (string name in (data.Abilities ?? new List<string>()).Take(MaxPerPawn))
            {
                AbilityDef def = Vanilla.Find<AbilityDef>(name);
                if (def != null && pawn.abilities != null && pawn.abilities.GetAbility(def) == null) pawn.abilities.GainAbility(def);
            }
        }

        /// <summary>Runs when all pawns are on the map. Pawns that could not be recreated are null.</summary>
        public static void Finish(List<Pawn> pawns, List<PawnData> datas)
        {
            Pawn At(int i) => i >= 0 && i < pawns.Count ? pawns[i] : null;
            for (int i = 0; i < pawns.Count; i++)
            {
                if (pawns[i] == null) continue;
                if (pawns[i].relations != null) pawns[i].relations.everSeenByPlayer = true;
                if (datas[i].Downed) state.SetValue(pawns[i].health, PawnHealthState.Down);
                foreach (RelationData r in Relations(datas[i]).Where(r => r.Direct))
                {
                    PawnRelationDef def = Vanilla.Find<PawnRelationDef>(r.Def);
                    Pawn other = At(r.Other);
                    if (def == null || def.implied || !IsWanted(def) || other == null || other == pawns[i] || pawns[i].relations == null || other.relations == null) continue;
                    if (!pawns[i].relations.DirectRelationExists(def, other)) pawns[i].relations.AddDirectRelation(def, other);
                }
            }
            for (int i = 0; i < pawns.Count; i++)
            {
                if (pawns[i] == null || !datas[i].Humanlike) continue;
                var text = new NeighborPawnComp { parent = pawns[i], props = new CompProperties(typeof(NeighborPawnComp)), Text = Describe(pawns[i], datas[i], At) };
                if (text.Text.Length > 0) pawns[i].AllComps.Add(text);
            }
        }

        private static IEnumerable<RelationData> Relations(PawnData data) => (data.Relations ?? new List<RelationData>()).Where(r => r != null).Take(MaxPerPawn);

        /// <summary>What the copy itself cannot show in the game's tabs.</summary>
        private static string Describe(Pawn pawn, PawnData data, Func<int, Pawn> at)
        {
            var lines = new List<string>();
            var standing = new List<string>();
            RoyalTitleDef title = Vanilla.Find<RoyalTitleDef>(data.Title);
            MutantDef mutant = Vanilla.Find<MutantDef>(data.Mutant);
            if (!string.IsNullOrEmpty(data.Ideo)) standing.Add(Names.With("NC_Ideo", Names.OneLine(data.Ideo)));
            if (!string.IsNullOrEmpty(data.Role)) standing.Add(Names.With("NC_Role", Names.OneLine(data.Role)));
            if (title != null) standing.Add(Names.With("NC_RoyalTitle", title.GetLabelCapFor(pawn)));
            if (data.Slave) standing.Add("NC_Slave".Translate());
            if (mutant != null) standing.Add(mutant.LabelCap);
            if (standing.Count > 0) lines.Add(string.Join(" · ", standing));

            // Titles and roles forbid work too.
            var missing = (WorkTags)data.Incapable & ~pawn.CombinedDisabledWorkTags;
            var tags = missing.GetAllSelectedItems<WorkTags>().Where(t => t != WorkTags.None).Select(t => t.LabelTranslated()).ToList();
            if (tags.Count > 0) lines.Add(Names.With("NC_AlsoIncapable", string.Join(", ", tags)));

            var family = new List<string>();
            foreach (RelationData r in Relations(data).Where(r => !r.Direct))
            {
                PawnRelationDef def = Vanilla.Find<PawnRelationDef>(r.Def);
                Pawn other = at(r.Other);
                if (def == null || other == null || other == pawn) continue;
                List<PawnRelationDef> shown = pawn.GetRelations(other).ToList();
                // "Kin" says nothing about someone who is already shown as a son.
                if (!shown.Contains(def) && (def != PawnRelationDefOf.Kin || shown.Count == 0))
                    family.Add(other.LabelShort + " (" + def.GetGenderSpecificLabel(other) + ")");
            }
            if (family.Count > 0) lines.Add(Names.With("NC_AlsoRelated", string.Join(", ", family.Take(6))));
            return string.Join("\n", lines);
        }
    }

    /// <summary>Adds lines to the text the game shows for a selected pawn.</summary>
    public class NeighborPawnComp : ThingComp
    {
        public string Text;

        public override string CompInspectStringExtra() => Text;
    }
}
