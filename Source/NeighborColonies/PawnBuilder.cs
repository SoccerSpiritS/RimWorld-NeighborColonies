using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using Verse;

namespace NeighborColonies
{
    /// <summary>Creates look-alikes of the snapshot's pawns, with no faction, titles or ideoligion.</summary>
    public static class PawnBuilder
    {
        private const float TicksPerYear = 3600000f;

        public static Pawn Spawn(Map map, PawnData data)
        {
            var cell = new IntVec3(data.X, 0, data.Z);
            if (!cell.InBounds(map)) return null;
            Pawn pawn = Build(data);
            if (pawn == null) return null;

            GenSpawn.Spawn(pawn, cell, map, new Rot4(data.Rot & 3));
            pawn.Drawer?.renderer?.SetAllGraphicsDirty();
            return pawn;
        }

        public static Pawn Build(PawnData data)
        {
            PawnKindDef kind = data.Humanlike ? PawnKindDefOf.Colonist : Vanilla.Find<PawnKindDef>(data.Kind);
            if (kind == null) return null;

            Pawn pawn = Generate(kind, data);
            if (data.Humanlike) ApplyPerson(pawn, data);
            // Last, because genes and gear bring conditions of their own.
            PawnDetails.ApplyHealth(pawn, data);
            if (data.Humanlike)
            {
                PawnDetails.ApplyAbilities(pawn, data);
                pawn.Notify_DisabledWorkTypesChanged();
            }
            if (data.First != null || data.Last != null) pawn.Name = new NameTriple(data.First ?? "", data.Nick ?? "", data.Last ?? "");
            else if (data.Nick != null) pawn.Name = new NameSingle(data.Nick);
            return pawn;
        }

        private static Pawn Generate(PawnKindDef kind, PawnData data)
        {
            var stage = (DevelopmentalStage)data.Stage;
            if (!data.Humanlike || stage == DevelopmentalStage.None) stage = DevelopmentalStage.Adult;
            float age = Math.Max(0, data.BiologicalTicks) / TicksPerYear;
            var request = new PawnGenerationRequest(kind,
                forceGenerateNewPawn: true,
                canGeneratePawnRelations: false,
                colonistRelationChanceFactor: 0f,
                allowFood: false,
                allowAddictions: false,
                fixedBiologicalAge: age,
                fixedChronologicalAge: Math.Max(age, data.ChronologicalTicks / TicksPerYear),
                fixedGender: kind.RaceProps.hasGenders ? (Gender)data.Gender : (Gender?)null,
                forceNoIdeo: true,
                // Otherwise some copies would be labelled as impossible to recruit, by chance.
                forceRecruitable: true,
                forbidAnyTitle: true,
                forcedXenotype: data.Humanlike ? XenotypeDefOf.Baseliner : null,
                developmentalStages: stage,
                forceNoGear: true);
            return PawnGenerator.GeneratePawn(request);
        }

        private static void ApplyPerson(Pawn pawn, PawnData data)
        {
            PawnDetails.ForgetIdeo(pawn);
            // The generated person is random, and a leftover trait would clash with the forced traits of genes.
            pawn.health.hediffSet.Clear();
            pawn.apparel.DestroyAll();
            pawn.equipment.DestroyAllEquipment();
            RemoveOwnTraits(pawn);
            ApplyGenes(pawn, data);

            pawn.story.Childhood = Vanilla.Find<BackstoryDef>(data.Childhood) ?? pawn.story.Childhood;
            pawn.story.Adulthood = Vanilla.Find<BackstoryDef>(data.Adulthood);

            RemoveOwnTraits(pawn);
            foreach (TraitData t in data.Traits ?? new List<TraitData>())
            {
                TraitDef def = Vanilla.Find<TraitDef>(t.Def);
                if (def != null && def.degreeDatas.Any(d => d.degree == t.Degree)) pawn.story.traits.GainTrait(new Trait(def, t.Degree, true));
            }
            foreach (SkillData s in data.Skills ?? new List<SkillData>())
            {
                SkillDef def = Vanilla.Find<SkillDef>(s.Def);
                SkillRecord skill = def == null ? null : pawn.skills?.GetSkill(def);
                if (skill == null) continue;
                skill.levelInt = Math.Max(0, Math.Min(20, s.Level));
                skill.passion = (Passion)Math.Max(0, Math.Min(2, s.Passion));
            }

            ApplyLooks(pawn, data);

            foreach (ThingData a in data.Apparel ?? new List<ThingData>())
            {
                if (!(GenStep_BuildSnapshot.Make(a) is Apparel apparel)) continue;
                PawnDetails.ApplyGear(apparel, a);
                pawn.apparel.Wear(apparel, false);
            }
            if (data.Weapon != null && GenStep_BuildSnapshot.Make(data.Weapon) is ThingWithComps weapon
                && weapon.def.equipmentType == EquipmentType.Primary)
            {
                PawnDetails.ApplyGear(weapon, data.Weapon);
                pawn.equipment.AddEquipment(weapon);
            }
        }

        private static void RemoveOwnTraits(Pawn pawn)
        {
            foreach (Trait trait in pawn.story.traits.allTraits.Where(t => t.sourceGene == null).ToList())
                pawn.story.traits.RemoveTrait(trait, true);
        }

        private static void ApplyGenes(Pawn pawn, PawnData data)
        {
            if (pawn.genes == null || data.Endogenes == null) return;
            foreach (Gene gene in pawn.genes.GenesListForReading.ToList()) pawn.genes.RemoveGene(gene);
            foreach (string name in data.Endogenes) AddGene(pawn, name, false);
            foreach (string name in data.Xenogenes ?? new List<string>()) AddGene(pawn, name, true);
            pawn.genes.SetXenotypeDirect(Vanilla.Find<XenotypeDef>(data.Xenotype) ?? XenotypeDefOf.Baseliner);
            pawn.genes.xenotypeName = data.XenotypeName;
        }

        private static void AddGene(Pawn pawn, string name, bool xenogene)
        {
            GeneDef def = Vanilla.Find<GeneDef>(name);
            if (def != null) pawn.genes.AddGene(def, xenogene);
        }

        /// <summary>Runs after genes, because adding genes changes hair, skin and head.</summary>
        private static void ApplyLooks(Pawn pawn, PawnData data)
        {
            Pawn_StoryTracker story = pawn.story;
            story.bodyType = Vanilla.Find<BodyTypeDef>(data.Body) ?? story.bodyType;
            story.headType = Vanilla.Find<HeadTypeDef>(data.Head) ?? story.headType;
            story.hairDef = Vanilla.Find<HairDef>(data.Hair) ?? story.hairDef;
            story.furDef = Vanilla.Find<FurDef>(data.Fur);
            story.HairColor = Vanilla.Unpack(data.HairColor) ?? story.HairColor;
            story.SkinColorBase = Vanilla.Unpack(data.SkinColor) ?? story.SkinColorBase;
            story.skinColorOverride = Vanilla.Unpack(data.SkinOverride);
            if (pawn.style == null) return;
            pawn.style.beardDef = Vanilla.Find<BeardDef>(data.Beard) ?? BeardDefOf.NoBeard;
            pawn.style.FaceTattoo = Vanilla.Find<TattooDef>(data.FaceTattoo) ?? TattooDefOf.NoTattoo_Face;
            pawn.style.BodyTattoo = Vanilla.Find<TattooDef>(data.BodyTattoo) ?? TattooDefOf.NoTattoo_Body;
        }
    }
}
