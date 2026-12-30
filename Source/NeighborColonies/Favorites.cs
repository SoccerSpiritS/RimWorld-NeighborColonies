using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using RimWorld;
using Verse;

namespace NeighborColonies
{
    /// <summary>
    /// Two ways to hold on to a colony: keep it exactly as it is now, or follow its owner.
    /// A followed colony changes with every update, but its last version stays when the owner stops sharing it.
    /// </summary>
    public static class Favorites
    {
        private static readonly Regex FileName = new Regex("^kept-([0-9a-f]{32}|local)-[0-9]{14}-[0-9a-f]{8}\\.rwcolony$");

        private static NeighborSettings Settings => NeighborMod.Settings;

        /// <summary>The author is part of the name, so that blocking someone also hides what was kept of them.</summary>
        public static bool TryReadName(string fileName, out string author)
        {
            Match m = FileName.Match(fileName);
            author = m.Success && m.Groups[1].Value != "local" ? m.Groups[1].Value : null;
            return m.Success;
        }

        /// <summary>Opened from the visit window only: nobody can tell whether they like a colony before seeing it.</summary>
        public static void OpenMenu(NeighborInfo info, Snapshot seen)
        {
            Find.WindowStack.Add(new FloatMenu(Options(info, seen)));
        }

        public static List<FloatMenuOption> Options(NeighborInfo info, Snapshot seen)
        {
            var options = new List<FloatMenuOption>();
            if (!info.Kept) options.Add(new FloatMenuOption("NC_Keep".Translate(), () => TryKeep(info, seen)));
            if (info.Author != null)
            {
                options.Add(Settings.IsFollowed(info.Author)
                    ? new FloatMenuOption("NC_UnfollowPerson".Translate(), () => Unfollow(info.Author))
                    : new FloatMenuOption("NC_Follow".Translate(), () => Follow(info.Author, info.Title)));
            }
            if (info.Kept) options.Add(new FloatMenuOption("NC_KeptDeleteThis".Translate(), () => ConfirmDelete(info)));
            return options;
        }

        private static void TryKeep(NeighborInfo info, Snapshot seen)
        {
            try
            {
                Messages.Message(Names.With(Keep(info, seen) ? "NC_KeepDone" : "NC_KeepAlready", info.Title), MessageTypeDefOf.TaskCompletion, false);
            }
            catch (Exception e)
            {
                Log.Error("[NeighborColonies] Could not keep the colony: " + e);
                Messages.Message("NC_SaveFailed".Translate(), MessageTypeDefOf.RejectInput, false);
            }
        }

        /// <summary>
        /// During a visit <paramref name="seen"/> is what the player is looking at. The file may already hold a newer version.
        /// Returns false if this moment had been kept before.
        /// </summary>
        public static bool Keep(NeighborInfo info, Snapshot seen = null)
        {
            Snapshot snapshot = seen ?? SnapshotFiles.Read(info.Path);
            string colony = ((uint)GenText.StableStringHash(snapshot.World + "/" + info.Id)).ToString("x8");
            string path = Path.Combine(SnapshotFiles.KeptFolder,
                "kept-" + (info.Author ?? "local") + "-" + snapshot.SavedAt.ToString("yyyyMMddHHmmss") + "-" + colony + SnapshotFiles.Extension);
            if (File.Exists(path)) return false;
            SnapshotFiles.Write(snapshot, path);
            Sharing.FilesChanged();
            return true;
        }

        public static void ConfirmDelete(NeighborInfo info)
        {
            Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation(Names.With("NC_KeptDeleteConfirm", info.Title, info.Details), () => Delete(info), true));
        }

        public static void Delete(NeighborInfo info)
        {
            if (!info.Kept) return;
            try
            {
                File.Delete(info.Path);
            }
            catch (IOException e)
            {
                Log.Warning("[NeighborColonies] " + e.Message);
            }
            Sharing.FilesChanged();
        }

        public static void Follow(string author, string name)
        {
            if (author == null || Settings.IsFollowed(author)) return;
            Settings.Followed.Add(new KnownAuthor { Author = author, Name = name });
            Settings.Write();
            Sharing.FilesChanged();
        }

        public static void Unfollow(string author)
        {
            Settings.Followed.RemoveAll(f => f.Author == author);
            Settings.Write();
            Sharing.FilesChanged();
            // Whatever is no longer on the server goes with this refresh.
            Sharing.RefreshNow();
        }
    }
}
