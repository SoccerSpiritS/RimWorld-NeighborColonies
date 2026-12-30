using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using RimWorld;
using UnityEngine;
using Verse;

namespace NeighborColonies
{
    public enum Visibility
    {
        /// <summary>Nothing is uploaded until the player has chosen.</summary>
        Undecided,
        Public,
        Unlisted,
        Off
    }

    public class BlockedAuthor : IExposable
    {
        public string Author;
        public string Name;

        public void ExposeData()
        {
            Scribe_Values.Look(ref Author, "author");
            Scribe_Values.Look(ref Name, "name");
        }
    }

    public class NeighborSettings : ModSettings
    {
        public Visibility Share = Visibility.Undecided;
        public bool Receive = true;
        /// <summary>Proves to the server that a colony is ours. Losing it means we can no longer change what we uploaded.</summary>
        private string ownerKey = "";
        /// <summary>Everything we uploaded and have not taken down.</summary>
        public List<string> Uploaded = new List<string>();
        /// <summary>What still has to be taken down, for example because the server could not be reached.</summary>
        public List<string> TakeDown = new List<string>();
        /// <summary>Codes of unlisted colonies that friends gave us.</summary>
        public List<string> Codes = new List<string>();
        public List<BlockedAuthor> Blocked = new List<BlockedAuthor>();

        public bool IsSharing => Share == Visibility.Public || Share == Visibility.Unlisted;

        public string OwnerKey
        {
            get
            {
                if (ownerKey.NullOrEmpty())
                {
                    ownerKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
                    Write();
                }
                return ownerKey;
            }
        }

        public bool IsBlocked(string author) => author != null && Blocked.Any(b => b.Author == author);

        public override void ExposeData()
        {
            Scribe_Values.Look(ref Share, "share", Visibility.Undecided);
            Scribe_Values.Look(ref Receive, "receive", true);
            Scribe_Values.Look(ref ownerKey, "ownerKey", "");
            Scribe_Collections.Look(ref Uploaded, "uploaded", LookMode.Value);
            Scribe_Collections.Look(ref TakeDown, "takeDown", LookMode.Value);
            Scribe_Collections.Look(ref Codes, "codes", LookMode.Value);
            Scribe_Collections.Look(ref Blocked, "blocked", LookMode.Deep);
            if (Uploaded == null) Uploaded = new List<string>();
            if (TakeDown == null) TakeDown = new List<string>();
            if (Codes == null) Codes = new List<string>();
            if (Blocked == null) Blocked = new List<BlockedAuthor>();
        }
    }

    public class NeighborMod : Mod
    {
        public static NeighborMod Instance;
        public static NeighborSettings Settings;

        public NeighborMod(ModContentPack content) : base(content)
        {
            Instance = this;
            Settings = GetSettings<NeighborSettings>();
#if SELFTEST
            // Tests must never reach the real server by accident.
            SharingClient.Server = new Uri(GenCommandLine.TryGetCommandLineArg("ncserver", out string address) ? address : "http://127.0.0.1:9");
#endif
        }

        public static string Label(Visibility visibility) => ("NC_Share" + visibility).Translate();

        public override string SettingsCategory() => "Neighbor Colonies";

        public override void DoSettingsWindowContents(Rect inRect)
        {
            Sharing.Update();
            var list = new Listing_Standard();
            list.Begin(inRect);

            list.Label("NC_ShareTitle".Translate());
            foreach (Visibility option in new[] { Visibility.Public, Visibility.Unlisted, Visibility.Off })
            {
                if (list.RadioButton(Label(option), Settings.Share == option, 12f) && Settings.Share != option) Sharing.SetVisibility(option);
                Gray(list, ("NC_Share" + option + "Desc").Translate());
            }
            Gray(list, "NC_ShareContent".Translate());
            list.GapLine();

            bool receive = Settings.Receive;
            list.CheckboxLabeled("NC_Receive".Translate(), ref Settings.Receive);
            if (receive != Settings.Receive) Sharing.RefreshNow();
            Gray(list, "NC_ReceiveDesc".Translate());
            list.GapLine();

            if (Settings.Blocked.Count == 0)
            {
                Gray(list, "NC_BlockedNone".Translate());
            }
            else if (list.ButtonText("NC_Blocked".Translate(Settings.Blocked.Count), null, 0.5f))
            {
                Find.WindowStack.Add(new FloatMenu(Settings.Blocked
                    .Select(b => new FloatMenuOption("NC_Unblock".Translate(b.Name ?? "?"), () => Sharing.Unblock(b.Author))).ToList()));
            }
            list.Gap();
            list.Label(Sharing.Status);
            list.End();
        }

        private static void Gray(Listing_Standard list, string text)
        {
            GUI.color = Color.gray;
            list.Label(text);
            GUI.color = Color.white;
        }

        /// <summary>Asked once. Watching works without it, but names and maps are only uploaded after a choice.</summary>
        public static void AskVisibility()
        {
            Find.WindowStack.Add(new Dialog_MessageBox("NC_AskText".Translate() + "\n\n" + "NC_ShareContent".Translate(),
                Label(Visibility.Off), () => Sharing.SetVisibility(Visibility.Off),
                Label(Visibility.Public), () => Sharing.SetVisibility(Visibility.Public), "NC_AskTitle".Translate())
            {
                // The window draws its buttons in the order B, C, A.
                buttonCText = Label(Visibility.Unlisted),
                buttonCAction = () => Sharing.SetVisibility(Visibility.Unlisted)
            });
        }
    }
}
