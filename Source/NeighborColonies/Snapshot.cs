using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using Verse;

namespace NeighborColonies
{
    /// <summary>A colony as plain data. Defs are stored by name, so nothing here depends on the game's save format.</summary>
    public class Snapshot
    {
        public const int CurrentFormat = 1;
        public const int MaxMapSide = 500;
        /// <summary>A real 250x250 colony has around 35,000 things. Far more than this would only freeze the game.</summary>
        public const int MaxThings = 300000;
        public const int MaxPawns = 1000;

        public int Format { get; set; } = CurrentFormat;
        /// <summary>Stays the same when the same colony is saved again.</summary>
        public string Id { get; set; }
        /// <summary>The game world the colony is from.</summary>
        public string World { get; set; }
        public float? Longitude { get; set; }
        public float? Latitude { get; set; }
        public string Colony { get; set; }
        public string Faction { get; set; }
        public string GameVersion { get; set; }
        public DateTime SavedAt { get; set; }
        public int SizeX { get; set; }
        public int SizeZ { get; set; }
        public string Biome { get; set; }
        /// <summary>The owner uses mods, and something from them was replaced or left out.</summary>
        public bool Incomplete { get; set; }

        public CellLayer Terrain { get; set; }
        public CellLayer UnderTerrain { get; set; }
        public CellLayer Foundation { get; set; }
        public CellLayer TerrainColor { get; set; }
        public CellLayer Roof { get; set; }
        public CellLayer Rock { get; set; }
        public CellLayer Fog { get; set; }

        public List<ThingData> Things { get; set; } = new List<ThingData>();
        public List<PawnData> Pawns { get; set; } = new List<PawnData>();
    }

    /// <summary>One value per map cell, stored as a palette plus (palette index, run length) pairs. Index -1 is empty.</summary>
    public class CellLayer
    {
        public List<string> Palette { get; set; } = new List<string>();
        public List<int> Runs { get; set; } = new List<int>();

        public static CellLayer Encode(int cells, Func<int, string> valueAt)
        {
            var layer = new CellLayer();
            var indexOf = new Dictionary<string, int>();
            int current = -1, length = 0;
            for (int i = 0; i < cells; i++)
            {
                string value = valueAt(i);
                int index = -1;
                if (value != null && !indexOf.TryGetValue(value, out index))
                {
                    index = layer.Palette.Count;
                    layer.Palette.Add(value);
                    indexOf[value] = index;
                }
                if (length > 0 && index != current)
                {
                    layer.Runs.Add(current);
                    layer.Runs.Add(length);
                    length = 0;
                }
                current = index;
                length++;
            }
            if (length > 0)
            {
                layer.Runs.Add(current);
                layer.Runs.Add(length);
            }
            return layer;
        }

        /// <summary>Calls <paramref name="action"/> for each non-empty cell, never going past <paramref name="cells"/>.</summary>
        public void ForEach(int cells, Action<int, int> action)
        {
            int cell = 0;
            for (int r = 0; r + 1 < Runs.Count; r += 2)
            {
                int index = Runs[r];
                int end = (int)Math.Min(cells, cell + (long)Math.Max(0, Runs[r + 1]));
                if (index >= 0 && index < Palette.Count)
                {
                    for (int i = cell; i < end; i++) action(i, index);
                }
                cell = end;
            }
        }
    }

    public class ThingData
    {
        public string Def { get; set; }
        public string Stuff { get; set; }
        public int X { get; set; }
        public int Z { get; set; }
        public int Rot { get; set; }
        public int Count { get; set; } = 1;
        public int? Quality { get; set; }
        public string Paint { get; set; }
        public float[] Color { get; set; }
        public string Style { get; set; }
        public float? Growth { get; set; }
        /// <summary>Def is packed up for carrying.</summary>
        public bool Minified { get; set; }

        // Only for what people wear and carry.
        /// <summary>Share of its hit points that is left, if any are missing.</summary>
        public float? Condition { get; set; }
        public bool Tainted { get; set; }
        public string Name { get; set; }
        public List<string> WeaponTraits { get; set; }
        public string WeaponColor { get; set; }
    }

    public class PawnData
    {
        public string Kind { get; set; }
        public bool Humanlike { get; set; }
        public string First { get; set; }
        public string Nick { get; set; }
        public string Last { get; set; }
        public int Gender { get; set; }
        public int Stage { get; set; }
        public long BiologicalTicks { get; set; }
        public long ChronologicalTicks { get; set; }
        public int X { get; set; }
        public int Z { get; set; }
        public int Rot { get; set; }

        public string Childhood { get; set; }
        public string Adulthood { get; set; }
        public List<SkillData> Skills { get; set; }
        public List<TraitData> Traits { get; set; }

        public string Xenotype { get; set; }
        public string XenotypeName { get; set; }
        public List<string> Endogenes { get; set; }
        public List<string> Xenogenes { get; set; }

        public string Body { get; set; }
        public string Head { get; set; }
        public string Hair { get; set; }
        public string Beard { get; set; }
        public string Fur { get; set; }
        public string FaceTattoo { get; set; }
        public string BodyTattoo { get; set; }
        public float[] HairColor { get; set; }
        public float[] SkinColor { get; set; }
        public float[] SkinOverride { get; set; }

        public List<ThingData> Apparel { get; set; }
        public ThingData Weapon { get; set; }

        /// <summary>Null in files from versions that did not save it.</summary>
        public List<HediffData> Health { get; set; }
        public bool Downed { get; set; }
        /// <summary>Work tags the pawn cannot do, whatever the reason.</summary>
        public int Incapable { get; set; }
        public List<string> Abilities { get; set; }
        public List<RelationData> Relations { get; set; }
        public string Ideo { get; set; }
        public string Role { get; set; }
        public string Title { get; set; }
        public string Mutant { get; set; }
        public bool Slave { get; set; }
    }

    public class HediffData
    {
        public string Def { get; set; }
        public string Part { get; set; }
        /// <summary>Tells left from right.</summary>
        public int PartIndex { get; set; }
        public float Severity { get; set; }
        public int Age { get; set; }
        public int Level { get; set; }
        public string Chemical { get; set; }
        public bool Fresh { get; set; }
        public string LastInjury { get; set; }
        public bool Permanent { get; set; }
        public int Pain { get; set; }
        public int TendTicks { get; set; }
        public float TendQuality { get; set; }
    }

    public class RelationData
    {
        public string Def { get; set; }
        /// <summary>Position of the other one in the list of pawns.</summary>
        public int Other { get; set; }
        /// <summary>Stored by the game itself and not derived from other relations.</summary>
        public bool Direct { get; set; }
    }

    public class SkillData
    {
        public string Def { get; set; }
        public int Level { get; set; }
        public int Passion { get; set; }
    }

    public class TraitData
    {
        public string Def { get; set; }
        public int Degree { get; set; }
    }

    public static class SnapshotFiles
    {
        public const string Extension = ".rwcolony";
        /// <summary>Files come from other people, so a tiny archive that unpacks into gigabytes must not be read.</summary>
        private const long MaxUnpackedBytes = 128L * 1024 * 1024;

        private static readonly JsonSerializerOptions Options = new JsonSerializerOptions
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault
        };

        public static string Folder
        {
            get
            {
                string path = Path.Combine(GenFilePaths.SaveDataFolderPath, "NeighborColonies");
                Directory.CreateDirectory(path);
                return path;
            }
        }

        /// <summary>Copies of what is on the server. Files that people put in <see cref="Folder"/> themselves are never touched.</summary>
        public static string SharedFolder
        {
            get
            {
                string path = Path.Combine(Folder, "Shared");
                Directory.CreateDirectory(path);
                return path;
            }
        }

        /// <summary>Colonies the player keeps as they were. Only the player deletes these.</summary>
        public static string KeptFolder
        {
            get
            {
                string path = Path.Combine(Folder, "Kept");
                Directory.CreateDirectory(path);
                return path;
            }
        }

        public static void Write(Snapshot snapshot, string path)
        {
            string temp = path + ".tmp";
            using (var file = File.Create(temp)) Write(snapshot, file);
            File.Move(temp, path, true);
        }

        public static void Write(Snapshot snapshot, Stream target)
        {
            using (var zip = new GZipStream(target, CompressionLevel.Optimal, true))
            {
                JsonSerializer.Serialize(zip, snapshot, Options);
            }
        }

        public static Snapshot Read(string path)
        {
            using (var file = File.OpenRead(path)) return Read(file);
        }

        public static Snapshot Read(Stream source)
        {
            using (var zip = new GZipStream(source, CompressionMode.Decompress))
            using (var buffer = new MemoryStream())
            {
                var chunk = new byte[81920];
                int read;
                while ((read = zip.Read(chunk, 0, chunk.Length)) > 0)
                {
                    if (buffer.Length + read > MaxUnpackedBytes) throw new InvalidDataException("Snapshot is too large.");
                    buffer.Write(chunk, 0, read);
                }
                buffer.Position = 0;
                var snapshot = JsonSerializer.Deserialize<Snapshot>(buffer, Options);
                Validate(snapshot);
                return snapshot;
            }
        }

        private static void Validate(Snapshot s)
        {
            if (s == null) throw new InvalidDataException("Empty snapshot.");
            if (s.Format != Snapshot.CurrentFormat) throw new InvalidDataException("Unsupported snapshot format " + s.Format + ".");
            if (s.SizeX < 10 || s.SizeZ < 10 || s.SizeX > Snapshot.MaxMapSide || s.SizeZ > Snapshot.MaxMapSide)
                throw new InvalidDataException("Bad map size " + s.SizeX + "x" + s.SizeZ + ".");
            if (s.Terrain == null || s.Things == null || s.Pawns == null) throw new InvalidDataException("Incomplete snapshot.");
            if (s.Things.Count > Snapshot.MaxThings || s.Pawns.Count > Snapshot.MaxPawns) throw new InvalidDataException("Too many things or pawns.");
            if (s.Id?.Length > 100 || s.World?.Length > 100) throw new InvalidDataException("Bad id.");
            if (s.Longitude is float lon && !(Math.Abs(lon) <= 180f) || s.Latitude is float lat && !(Math.Abs(lat) <= 90f))
                throw new InvalidDataException("Bad position.");
        }
    }
}
