#if SELFTEST
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using RimWorld;
using UnityEngine;
using Verse;

namespace NeighborColonies
{
    /// <summary>
    /// The self-test for sharing, run instead of the normal one with -ncserver=http://127.0.0.1:port.
    /// Plays two friends itself and leaves nothing on the server.
    /// </summary>
    public static class ServerTest
    {
        private const string PublicId = "friend-public-1", HiddenId = "friend-hidden-1";
        private static readonly string publicKey = NewKey(), hiddenKey = NewKey();
        private static List<SharingClient.Colony> listed;
        private static string ownId, ownCode, firstUpload;
        private static Uri server;
        private static int tries, files;

        /// <summary>Set when a step has to be repeated, because the real server shows changes only after a while.</summary>
        public static bool Again { get; private set; }

        public static bool Wanted() => GenCommandLine.TryGetCommandLineArg("ncserver", out _);

        private static NeighborSettings Settings => NeighborMod.Settings;
        private static string NewKey() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        private static NeighborInfo Shown(string id) => Find.WorldObjects.AllWorldObjects.OfType<NeighborSettlement>().FirstOrDefault(n => n.Info.Id == id)?.Info;
        private static int FileCount() => Directory.GetFiles(SnapshotFiles.SharedFolder).Length;
        private static void Fetch() => listed = Task.Run(SharingClient.List).Result;
        private static SharingClient.Colony Own() => listed.FirstOrDefault(c => c.Id == ownId);
        private static bool Works(string code) => Task.Run(() => SharingClient.CodeWorks(code)).Result;
        private static void Do(Func<Task> work) => Task.Run(work).Wait();
        private static void Picture(string name) => ScreenCapture.CaptureScreenshot(Path.Combine(GenFilePaths.SaveDataFolderPath, name));

        private static bool WaitFor(bool ready, bool refresh, Action<string> say)
        {
            Again = !ready && ++tries < 40;
            if (Again)
            {
                if (refresh) Sharing.RefreshNow();
                say("waiting");
                return true;
            }
            if (tries > 0) say("waited " + tries + " times");
            tries = 0;
            return false;
        }

        /// <summary>Returns false when there is nothing left to do.</summary>
        public static bool Run(int step, Action<bool, string> check, Action<string> say)
        {
            Again = false;
            switch (step)
            {
                case 0:
                    Find.TickManager.Pause();
                    check(Settings.Share != Visibility.Undecided || Find.WindowStack.Windows.OfType<Dialog_MessageBox>().Any(w => w.buttonCText != null),
                        "a new player is asked about sharing");
                    SelfTest.CloseDialogs();
                    server = SharingClient.Server;
                    Settings.Codes.Clear();
                    Settings.Blocked.Clear();
                    Settings.Receive = true;
                    Sharing.SetVisibility(Visibility.Off);
                    Map home = Find.Maps.First(m => m.IsPlayerHome);
                    ownId = Exporter.IdOf(home);
                    ownCode = SharingClient.CodeOf(Settings.OwnerKey, ownId);
                    foreach (string id in new[] { PublicId, HiddenId })
                    {
                        Snapshot friend = Exporter.Capture(home);
                        friend.Id = id;
                        friend.World = "friend";
                        friend.Faction = id;
                        Do(() => SharingClient.Upload(id == PublicId ? publicKey : hiddenKey, friend, id == HiddenId));
                    }
                    GameDataSaveLoader.SaveGame("nctest-server");
                    return true;
                case 1:
                    if (WaitFor(Shown(PublicId) != null, true, say)) return true;
                    Fetch();
                    check(Shown(PublicId) != null, "a public colony appears without any setup");
                    check(Own() == null && !Works(ownCode), "nothing is uploaded while sharing is off");
                    check(Shown(HiddenId) == null && listed.All(c => c.Id != HiddenId), "an unlisted colony is not visible to others");
                    check(Sharing.AddCode("nonsense") != null, "nonsense is not accepted as a code");
                    check(Sharing.AddCode("  " + SharingClient.CodeOf(hiddenKey, HiddenId).ToUpperInvariant() + " ") == null, "a pasted code is accepted");
                    return true;
                case 2:
                    if (WaitFor(Shown(HiddenId) != null, true, say)) return true;
                    check(Shown(HiddenId)?.Code != null, "the unlisted colony appears with its code");
                    Sharing.SetVisibility(Visibility.Public);
                    return true;
                case 3:
                    Fetch();
                    if (WaitFor(Own() != null, false, say)) return true;
                    firstUpload = Own()?.UpdatedAt;
                    check(firstUpload != null && !Works(ownCode), "choosing public uploads the colony, status: " + Sharing.Status);
                    check(Shown(ownId) == null, "own colony is not a neighbor");
                    GameDataSaveLoader.SaveGame("nctest-server");
                    return true;
                case 4:
                    Fetch();
                    check(Own()?.UpdatedAt == firstUpload, "saving right away does not upload again");
                    Sharing.SetVisibility(Visibility.Unlisted);
                    return true;
                case 5:
                    Fetch();
                    if (WaitFor(Own() == null && Works(ownCode), false, say)) return true;
                    check(Own() == null && Works(ownCode), "choosing unlisted removes it from the list and opens its code");
                    check(Sharing.AddCode(ownCode) != null, "the own code is refused with a message");
                    Find.MainTabsRoot.SetCurrentTab(DefDatabase<MainButtonDef>.GetNamed("NC_Neighbors"));
                    return true;
                case 6:
                    Picture("shot5-shared.png");
                    return true;
                case 7:
                    Find.MainTabsRoot.EscapeCurrentTab(false);
                    Find.WindowStack.Add(new Dialog_ModSettings(NeighborMod.Instance));
                    return true;
                case 8:
                    Picture("shot6-settings.png");
                    return true;
                case 9:
                    Find.WindowStack.TryRemove(typeof(Dialog_ModSettings), false);
                    NeighborMod.AskVisibility();
                    return true;
                case 10:
                    Picture("shot7-ask.png");
                    return true;
                case 11:
                    Find.WindowStack.TryRemove(typeof(Dialog_MessageBox), false);
                    Visit.Open(Shown(PublicId));
                    return true;
                case 12:
                    check(Visit.Active && GenStep_BuildSnapshot.Skipped == 0, "a downloaded colony can be visited");
                    Picture("shot8-visit.png");
                    return true;
                case 13:
                    NeighborInfo target = Shown(PublicId);
                    Find.WindowStack.TryRemove(typeof(Window_Visit), false);
                    Sharing.Block(target.Author, target.Title);
                    check(!File.Exists(target.Path) && Shown(PublicId) == null && NeighborFiles.All().All(n => n.Id != PublicId), "blocking hides the person at once");
                    check(Shown(HiddenId) != null, "others stay visible");
                    Sharing.RefreshNow();
                    return true;
                case 14:
                    check(Shown(PublicId) == null, "a blocked person does not come back");
                    Sharing.Unblock(SharingClient.AuthorOf(publicKey));
                    return true;
                case 15:
                    if (WaitFor(Shown(PublicId) != null, true, say)) return true;
                    check(Shown(PublicId) != null, "unblocking brings the person back");
                    Sharing.RemoveCode(SharingClient.CodeOf(hiddenKey, HiddenId));
                    check(Shown(HiddenId) == null, "removing a code hides its colony");
                    files = FileCount();
                    SharingClient.Server = new Uri("http://127.0.0.1:9");
                    Sharing.RefreshNow();
                    return true;
                case 16:
                    check(FileCount() == files && Shown(PublicId) != null, "an unreachable server deletes nothing, status: " + Sharing.Status);
                    Sharing.SetVisibility(Visibility.Off);
                    return true;
                case 17:
                    check(Settings.TakeDown.Contains(ownId), "a failed removal is remembered");
                    SharingClient.Server = server;
                    Do(() => SharingClient.Delete(publicKey, PublicId));
                    Do(() => SharingClient.Delete(hiddenKey, HiddenId));
                    GameDataSaveLoader.SaveGame("nctest-server");
                    return true;
                case 18:
                    Fetch();
                    if (WaitFor(Own() == null && !Works(ownCode) && listed.All(c => c.Id != PublicId) && Shown(PublicId) == null, true, say)) return true;
                    check(Settings.TakeDown.Count == 0 && Settings.Uploaded.Count == 0 && !Works(ownCode), "the removal is repeated with the next save");
                    check(Shown(PublicId) == null, "a colony removed from the server disappears");
                    say("left on the server: " + listed.Count);
                    return false;
            }
            return false;
        }
    }
}
#endif
