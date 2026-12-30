using System.Linq;
using RimWorld;
using UnityEngine;
using Verse;

namespace NeighborColonies
{
    /// <summary>Keeps snapshots to Core and official DLC content, replacing what would leave a hole in the map.</summary>
    public static class Vanilla
    {
        /// <summary>The last content from a mod that was asked about. Shows after saving a colony whether anything was left out.</summary>
        public static string LastModded;

        public static bool Is(Def def)
        {
            if (def == null) return false;
            if (def.modContentPack != null && def.modContentPack.IsOfficialMod) return true;
            LastModded = def.defName;
            return false;
        }

        public static string Name(Def def) => Is(def) ? def.defName : null;

        public static string Terrain(TerrainDef def)
        {
            if (def == null) return null;
            if (Is(def)) return def.defName;
            if (def.isFoundation || def.temporary) return null;
            return def.layerable ? TerrainDefOf.Concrete.defName : TerrainDefOf.Soil.defName;
        }

        public static string Rock(ThingDef def) => Is(def) ? def.defName : ThingDefOf.Granite.defName;

        /// <summary>The vanilla def to store for this thing, or null to leave it out.</summary>
        public static ThingDef Thing(ThingDef def)
        {
            if (Is(def)) return def;
            if (def.category != ThingCategory.Building || def.Size != IntVec2.One) return null;
            if (def.IsDoor) return ThingDefOf.Door;
            if (def.Fillage == FillCategory.Full && def.holdsRoof) return ThingDefOf.Wall;
            return null;
        }

        public static ThingDef Stuff(ThingDef def, ThingDef stuff)
        {
            if (!def.MadeFromStuff) return null;
            if (Is(stuff) && stuff.stuffProps != null && stuff.stuffProps.CanMake(def)) return stuff;
            if (ThingDefOf.Steel.stuffProps.CanMake(def)) return ThingDefOf.Steel;
            return GenStuff.AllowedStuffsFor(def).FirstOrDefault(Is) ?? GenStuff.DefaultStuffFor(def);
        }

        public static T Find<T>(string name) where T : Def =>
            string.IsNullOrEmpty(name) ? null : DefDatabase<T>.GetNamedSilentFail(name);

        public static float[] Pack(Color c) => new[] { c.r, c.g, c.b, c.a };

        public static Color? Unpack(float[] c) => c != null && c.Length == 4 ? new Color(c[0], c[1], c[2], c[3]) : (Color?)null;
    }
}
