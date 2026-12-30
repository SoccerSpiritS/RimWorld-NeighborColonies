using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace NeighborColonies
{
    public static class Exporter
    {
        /// <summary>Saves the map and returns the file path. The same colony always overwrites its own file.</summary>
        public static string SaveToFile(Map map)
        {
            Snapshot snapshot = Capture(map);
            string name = snapshot.Faction + " - " + snapshot.Colony;
            foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            if (name.Length > 80) name = name.Substring(0, 80);
            string id = snapshot.World.Substring(0, 8) + "-" + map.uniqueID;
            string path = Path.Combine(SnapshotFiles.Folder, name + " " + id + SnapshotFiles.Extension);
            SnapshotFiles.Write(snapshot, path);
            NeighborMod.Settings.RememberWorld(snapshot.World);
            return path;
        }

        public static string IdOf(Map map) => NeighborWorldComponent.Instance.Id + "-" + map.uniqueID;

        public static string ColonyName(Map map) => (map.Parent as Settlement)?.Name ?? map.Parent?.LabelCap ?? "?";

        public static Snapshot Capture(Map map)
        {
            int cells = map.cellIndices.NumGridCells;
            TerrainGrid terrain = map.terrainGrid;
            var rocks = new string[cells];
            string world = NeighborWorldComponent.Instance.Id;
            Vanilla.LastModded = null;
            var snapshot = new Snapshot
            {
                Id = IdOf(map),
                World = world,
                Colony = ColonyName(map),
                Faction = Faction.OfPlayer.Name,
                GameVersion = VersionControl.CurrentVersionString,
                SavedAt = DateTime.UtcNow,
                SizeX = map.Size.x,
                SizeZ = map.Size.z,
                Biome = Vanilla.Name(map.Biome),
                Terrain = CellLayer.Encode(cells, i => Vanilla.Terrain(terrain.topGrid[i])),
                UnderTerrain = CellLayer.Encode(cells, i => Vanilla.Terrain(terrain.UnderTerrainAt(i))),
                Foundation = CellLayer.Encode(cells, i => Vanilla.Terrain(terrain.FoundationAt(i))),
                TerrainColor = CellLayer.Encode(cells, i => Vanilla.Name(terrain.colorGrid[i])),
                Roof = CellLayer.Encode(cells, i => RoofName(map.roofGrid.RoofAt(i))),
                Fog = CellLayer.Encode(cells, i => map.fogGrid.IsFogged(i) ? "1" : null)
            };

            if (map.Tile.Valid)
            {
                var position = Find.WorldGrid.LongLatOf(map.Tile);
                snapshot.Longitude = position.x;
                snapshot.Latitude = position.y;
            }

            foreach (Thing thing in map.listerThings.AllThings)
            {
                if (IsRock(thing.def))
                {
                    rocks[map.cellIndices.CellToIndex(thing.Position)] = Vanilla.Rock(thing.def);
                }
                else if (!thing.Position.Fogged(map))
                {
                    ThingData data = CaptureSpawned(thing);
                    if (data != null) snapshot.Things.Add(data);
                }
            }
            snapshot.Rock = CellLayer.Encode(cells, i => rocks[i]);

            snapshot.Pawns = CapturePawns(map.mapPawns.SpawnedPawnsInFaction(Faction.OfPlayer));
            snapshot.Incomplete = Vanilla.LastModded != null;
            return snapshot;
        }

        public static List<PawnData> CapturePawns(IEnumerable<Pawn> pawns)
        {
            var kept = new List<Pawn>();
            var datas = new List<PawnData>();
            foreach (Pawn pawn in pawns)
            {
                PawnData data = CapturePawn(pawn);
                if (data == null) continue;
                kept.Add(pawn);
                datas.Add(data);
            }
            PawnDetails.CaptureRelations(kept, datas);
            return datas;
        }

        private static string RoofName(RoofDef roof)
        {
            if (roof == null) return null;
            return Vanilla.Name(roof) ?? (roof.isNatural ? RoofDefOf.RoofRockThin : RoofDefOf.RoofConstructed).defName;
        }

        private static bool IsRock(ThingDef def) =>
            def.building != null && def.Size == IntVec2.One && (def.building.isNaturalRock || def.mineable);

        private static ThingData CaptureSpawned(Thing thing)
        {
            switch (thing.def.category)
            {
                case ThingCategory.Building:
                    // Spawning a second monolith would replace the visitor's own one in their game state.
                    if (thing is Blueprint || thing is Frame || thing is Building_VoidMonolith) return null;
                    break;
                case ThingCategory.Item:
                    if (thing is Corpse || thing is UnfinishedThing) return null;
                    break;
                case ThingCategory.Plant:
                case ThingCategory.Filth:
                    break;
                default:
                    return null;
            }
            if (thing is MinifiedThing packed)
            {
                ThingData inner = packed.InnerThing == null ? null : CaptureThing(packed.InnerThing);
                if (inner == null) return null;
                inner.Minified = true;
                return Place(inner, thing);
            }
            ThingData data = CaptureThing(thing);
            return data == null ? null : Place(data, thing);
        }

        private static ThingData Place(ThingData data, Thing thing)
        {
            data.X = thing.Position.x;
            data.Z = thing.Position.z;
            data.Rot = thing.Rotation.AsInt;
            return data;
        }

        private static ThingData CaptureThing(Thing thing)
        {
            ThingDef def = Vanilla.Thing(thing.def);
            if (def == null) return null;
            var data = new ThingData
            {
                Def = def.defName,
                Stuff = Vanilla.Stuff(def, thing.Stuff)?.defName,
                Count = thing is Filth filth ? filth.thickness : thing.stackCount
            };
            if (thing.TryGetQuality(out QualityCategory quality)) data.Quality = (int)quality;
            if (thing is Building building) data.Paint = Vanilla.Name(building.PaintColorDef);
            CompColorable color = thing.TryGetComp<CompColorable>();
            if (color != null && color.Active) data.Color = Vanilla.Pack(color.Color);
            if (def == thing.def) data.Style = Vanilla.Name(thing.StyleDef);
            if (thing is Plant plant) data.Growth = plant.Growth;
            return data;
        }

        private static PawnData CapturePawn(Pawn pawn)
        {
            bool humanlike = pawn.RaceProps.Humanlike;
            if (!humanlike && !Vanilla.Is(pawn.kindDef)) return null;

            var data = new PawnData
            {
                Kind = humanlike ? null : pawn.kindDef.defName,
                Humanlike = humanlike,
                Gender = (int)pawn.gender,
                Stage = (int)pawn.DevelopmentalStage,
                BiologicalTicks = pawn.ageTracker.AgeBiologicalTicks,
                ChronologicalTicks = pawn.ageTracker.AgeChronologicalTicks,
                X = pawn.Position.x,
                Z = pawn.Position.z,
                Rot = pawn.Rotation.AsInt
            };
            if (pawn.Name is NameTriple triple)
            {
                data.First = triple.First;
                data.Nick = triple.Nick;
                data.Last = triple.Last;
            }
            else if (pawn.Name != null)
            {
                data.Nick = pawn.Name.ToStringFull;
            }
            PawnDetails.Capture(pawn, data);
            if (!humanlike) return data;

            data.Skills = pawn.skills?.skills.Where(s => Vanilla.Is(s.def))
                .Select(s => new SkillData { Def = s.def.defName, Level = s.levelInt, Passion = (int)s.passion }).ToList();
            data.Traits = pawn.story.traits.allTraits.Where(t => Vanilla.Is(t.def) && t.sourceGene == null)
                .Select(t => new TraitData { Def = t.def.defName, Degree = t.Degree }).ToList();
            data.Childhood = Vanilla.Name(pawn.story.Childhood);
            data.Adulthood = Vanilla.Name(pawn.story.Adulthood);
            data.Body = Vanilla.Name(pawn.story.bodyType);
            data.Head = Vanilla.Name(pawn.story.headType);
            data.Hair = Vanilla.Name(pawn.story.hairDef);
            data.Fur = Vanilla.Name(pawn.story.furDef);
            data.HairColor = Vanilla.Pack(pawn.story.HairColor);
            data.SkinColor = Vanilla.Pack(pawn.story.SkinColorBase);
            if (pawn.story.skinColorOverride.HasValue) data.SkinOverride = Vanilla.Pack(pawn.story.skinColorOverride.Value);
            if (pawn.style != null)
            {
                data.Beard = Vanilla.Name(pawn.style.beardDef);
                data.FaceTattoo = Vanilla.Name(pawn.style.FaceTattoo);
                data.BodyTattoo = Vanilla.Name(pawn.style.BodyTattoo);
            }
            if (pawn.genes != null)
            {
                data.Xenotype = Vanilla.Name(pawn.genes.Xenotype);
                data.XenotypeName = pawn.genes.xenotypeName;
                data.Endogenes = pawn.genes.Endogenes.Select(g => Vanilla.Name(g.def)).Where(n => n != null).ToList();
                data.Xenogenes = pawn.genes.Xenogenes.Select(g => Vanilla.Name(g.def)).Where(n => n != null).ToList();
            }
            data.Apparel = pawn.apparel?.WornApparel.Select(a => PawnDetails.CaptureGear(a, CaptureThing(a))).Where(a => a != null).ToList();
            if (pawn.equipment?.Primary != null) data.Weapon = PawnDetails.CaptureGear(pawn.equipment.Primary, CaptureThing(pawn.equipment.Primary));
            return data;
        }
    }
}
