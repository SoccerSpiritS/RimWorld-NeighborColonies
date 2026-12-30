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

    public class KnownAuthor : IExposable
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
        /// <summary>Goes up when more is uploaded than before. Whoever agreed to less is asked again.</summary>
        private const int CurrentContent = 2;
        private int agreedContent;
        public bool HasAgreed => agreedContent >= CurrentContent;
        public void Agree() => agreedContent = CurrentContent;
#if SELFTEST
        public void TestAgreedToLess() => agreedContent = 0;
#endif
        public bool Receive = true;

        /// <summary>As long as a settlement of the game keeps its goods before it restocks.</summary>
        public const int DefaultDays = 30;
        public const int MinStayDays = 5, MaxDays = 600;
        /// <summary>The server lists no more than 100.</summary>
        public const int DefaultMaxPublic = 50, MinMaxPublic = 5, MaxMaxPublic = 100;
        public const int DefaultMinDistance = 5, MaxMinDistance = 10;
        /// <summary>In tiles, to the player's own colonies and between neighbors.</summary>
        public int MinDistance = DefaultMinDistance;
        public int StayDays = DefaultDays;
        /// <summary>0 means that nobody ever leaves.</summary>
        public int AwayDays = DefaultDays;
        public int MaxPublic = DefaultMaxPublic;
        /// <summary>Also applies to colonies from codes and files.</summary>
        public bool AddedComeAndGo;
        /// <summary>Whether the window of a visit is shrunk to its buttons. Remembered for the next visit.</summary>
        public bool CollapseVisit;
        public bool Announce;

        public void ResetNeighbors()
        {
            Receive = true;
            StayDays = AwayDays = DefaultDays;
            MaxPublic = DefaultMaxPublic;
            MinDistance = DefaultMinDistance;
            AddedComeAndGo = Announce = false;
        }

        /// <summary>Proves to the server that a colony is ours. Losing it means we can no longer change what we uploaded.</summary>
        private string ownerKey = "";
        /// <summary>Everything we uploaded and have not taken down.</summary>
        public List<string> Uploaded = new List<string>();
        /// <summary>The colony the player picked for sharing, if there are several.</summary>
        public string Chosen;
        /// <summary>The gravship of the shared colony, if it has one. Each landing makes a new map, and the ship tells which one it is.</summary>
        public string Ship;
        /// <summary>What the server has confirmed: visibility and time for each uploaded colony.</summary>
        public Dictionary<string, string> Online = new Dictionary<string, string>();
        /// <summary>Game worlds the player has played on this PC. Files from them are the player's own.</summary>
        private List<string> ownWorlds = new List<string>();
        /// <summary>What still has to be taken down, for example because the server could not be reached.</summary>
        public List<string> TakeDown = new List<string>();
        /// <summary>Codes of unlisted colonies that friends gave us.</summary>
        public List<string> Codes = new List<string>();
        public List<KnownAuthor> Blocked = new List<KnownAuthor>();
        public List<KnownAuthor> Followed = new List<KnownAuthor>();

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

        public bool IsOwnWorld(string world) => world != null && ownWorlds.Contains(world);

        public void RememberWorld(string world)
        {
            if (IsOwnWorld(world)) return;
            ownWorlds.Add(world);
            Write();
        }

        public bool IsBlocked(string author) => author != null && Blocked.Any(b => b.Author == author);

        public bool IsFollowed(string author) => author != null && Followed.Any(f => f.Author == author);

        public override void ExposeData()
        {
            Scribe_Values.Look(ref Share, "share", Visibility.Undecided);
            Scribe_Values.Look(ref agreedContent, "agreedContent");
            Scribe_Values.Look(ref Receive, "receive", true);
            Scribe_Values.Look(ref StayDays, "stayDays", DefaultDays);
            Scribe_Values.Look(ref AwayDays, "awayDays", DefaultDays);
            Scribe_Values.Look(ref MaxPublic, "maxPublic", DefaultMaxPublic);
            Scribe_Values.Look(ref MinDistance, "minDistance", DefaultMinDistance);
            Scribe_Values.Look(ref AddedComeAndGo, "addedComeAndGo");
            Scribe_Values.Look(ref CollapseVisit, "collapseVisit");
            Scribe_Values.Look(ref Announce, "announce");
            // The file can be edited by hand, and a stay of 0 days would never end.
            StayDays = Mathf.Clamp(StayDays, MinStayDays, MaxDays);
            AwayDays = Mathf.Clamp(AwayDays, 0, MaxDays);
            MaxPublic = Mathf.Clamp(MaxPublic, MinMaxPublic, MaxMaxPublic);
            MinDistance = Mathf.Clamp(MinDistance, 1, MaxMinDistance);
            Scribe_Values.Look(ref ownerKey, "ownerKey", "");
            Scribe_Collections.Look(ref Uploaded, "uploaded", LookMode.Value);
            Scribe_Values.Look(ref Chosen, "chosen");
            Scribe_Values.Look(ref Ship, "ship");
            Scribe_Collections.Look(ref Online, "online", LookMode.Value, LookMode.Value);
            Scribe_Collections.Look(ref ownWorlds, "ownWorlds", LookMode.Value);
            if (Online == null) Online = new Dictionary<string, string>();
            if (ownWorlds == null) ownWorlds = new List<string>();
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                // Earlier versions only remembered worlds whose colony was saved as a file. An id is the world and the number of the map.
                foreach (string id in Uploaded.Concat(TakeDown).Concat(Online.Keys))
                {
                    int end = id?.LastIndexOf('-') ?? -1;
                    if (end > 0 && !ownWorlds.Contains(id.Substring(0, end))) ownWorlds.Add(id.Substring(0, end));
                }
            }
            Scribe_Collections.Look(ref TakeDown, "takeDown", LookMode.Value);
            Scribe_Collections.Look(ref Codes, "codes", LookMode.Value);
            Scribe_Collections.Look(ref Blocked, "blocked", LookMode.Deep);
            Scribe_Collections.Look(ref Followed, "followed", LookMode.Deep);
            if (Uploaded == null) Uploaded = new List<string>();
            if (TakeDown == null) TakeDown = new List<string>();
            if (Codes == null) Codes = new List<string>();
            if (Blocked == null) Blocked = new List<KnownAuthor>();
            if (Followed == null) Followed = new List<KnownAuthor>();
        }
    }

    public class NeighborMod : Mod
    {
        public static NeighborMod Instance;
        public static NeighborSettings Settings;
        private Vector2 scroll;
        private float height = 1000f;
        private string typedStay, typedAway, typedMax, typedDistance;
        private (bool, int) asked;

        public NeighborMod(ModContentPack content) : base(content)
        {
            Instance = this;
            Settings = GetSettings<NeighborSettings>();
            asked = (Settings.Receive, Settings.MaxPublic);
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
            var view = new Rect(0f, 0f, inRect.width - 20f, height);
            Widgets.BeginScrollView(inRect, ref scroll, view);
            var list = new Listing_Standard { maxOneColumn = true };
            list.Begin(new Rect(0f, 0f, view.width, 10000f));

            list.Label("NC_ShareTitle".Translate());
            foreach (Visibility option in new[] { Visibility.Public, Visibility.Unlisted, Visibility.Off })
            {
                if (list.RadioButton(Label(option), Settings.Share == option, 12f) && Settings.Share != option) Sharing.SetVisibility(option);
                Gray(list, ("NC_Share" + option + "Desc").Translate());
            }
            Gray(list, "NC_ShareContent".Translate());
            list.GapLine();

            list.CheckboxLabeled("NC_Receive".Translate(), ref Settings.Receive);
            Gray(list, "NC_ReceiveDesc".Translate());
            if (Settings.Receive)
                Number(list, "NC_MaxPublic".Translate(), ref Settings.MaxPublic, NeighborSettings.MinMaxPublic, NeighborSettings.MaxMaxPublic, NeighborSettings.MaxMaxPublic, ref typedMax);
            Number(list, "NC_MinDistance".Translate(), ref Settings.MinDistance, 1, NeighborSettings.MaxMinDistance, NeighborSettings.MaxMinDistance, ref typedDistance);
            list.GapLine();

            Number(list, "NC_StayDays".Translate(), ref Settings.StayDays, NeighborSettings.MinStayDays, 60, NeighborSettings.MaxDays, ref typedStay);
            Number(list, "NC_AwayDays".Translate(), ref Settings.AwayDays, 0, 60, NeighborSettings.MaxDays, ref typedAway);
            Gray(list, (Settings.AwayDays == 0 ? "NC_NeverAway" : "NC_DaysDesc").Translate(NeighborSettings.MaxDays));
            if (Settings.AwayDays > 0)
            {
                list.CheckboxLabeled("NC_AddedComeAndGo".Translate(), ref Settings.AddedComeAndGo);
                list.CheckboxLabeled("NC_Announce".Translate(), ref Settings.Announce);
            }
            if (list.ButtonText("NC_Reset".Translate(), null, 0.5f))
            {
                Settings.ResetNeighbors();
                typedStay = typedAway = typedMax = typedDistance = null;
            }
            list.GapLine();

            if (Settings.Followed.Count > 0 && list.ButtonText("NC_FollowedList".Translate(Settings.Followed.Count), null, 0.5f))
            {
                Find.WindowStack.Add(new FloatMenu(Settings.Followed
                    .Select(f => new FloatMenuOption(Names.With("NC_UnfollowName", f.Name ?? "?"), () => Favorites.Unfollow(f.Author))).ToList()));
            }
            if (Settings.Blocked.Count == 0)
            {
                Gray(list, "NC_BlockedNone".Translate());
            }
            else if (list.ButtonText("NC_Blocked".Translate(Settings.Blocked.Count), null, 0.5f))
            {
                Find.WindowStack.Add(new FloatMenu(Settings.Blocked
                    .Select(b => new FloatMenuOption(Names.With("NC_Unblock", b.Name ?? "?"), () => Sharing.Unblock(b.Author))).ToList()));
            }
            list.Gap();
            list.Label(Sharing.Status);
            height = list.CurHeight;
            list.End();
            Widgets.EndScrollView();
        }

        /// <summary>Called when the settings are closed.</summary>
        public override void WriteSettings()
        {
            base.WriteSettings();
            typedStay = typedAway = typedMax = typedDistance = null;
            Sharing.FilesChanged();
            if (asked == (Settings.Receive, Settings.MaxPublic)) return;
            asked = (Settings.Receive, Settings.MaxPublic);
            Sharing.RefreshNow();
        }

        /// <summary>A slider for the usual range and a field that also takes numbers beyond it.</summary>
        private static void Number(Listing_Standard list, string label, ref int value, int min, int sliderMax, int max, ref string typed)
        {
            Rect row = list.GetRect(30f);
            Widgets.Label(new Rect(row.x, row.y + 3f, 330f, row.height), label);
            var field = new Rect(row.xMax - 60f, row.y + 1f, 60f, 26f);
            float shown = Mathf.Min(value, sliderMax);
            float moved = Widgets.HorizontalSlider(new Rect(row.x + 340f, row.y, field.x - row.x - 355f, row.height), shown, min, sliderMax, true, roundTo: 1f);
            if (Mathf.RoundToInt(moved) != Mathf.RoundToInt(shown))
            {
                value = Mathf.RoundToInt(moved);
                typed = null;
            }
            string before = typed ?? value.ToString(), after = Widgets.TextField(field, before);
            if (after == before) return;
            // Half-typed numbers stay in the field but are not used.
            typed = after;
            if (int.TryParse(after, out int number) && number >= min && number <= max) value = number;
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
            Find.WindowStack.Add(new Dialog_MessageBox((Settings.IsSharing ? "NC_AskMore" : "NC_AskText").Translate() + "\n\n" + "NC_ShareContent".Translate(),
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
