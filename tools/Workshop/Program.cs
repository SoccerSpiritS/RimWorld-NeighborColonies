// Uploads the mod to the Steam Workshop as private or unlisted.
// The game's own upload button sends the whole mod folder, including .git and the sources, and sets no visibility.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Xml.Linq;
using Steamworks;

string[] published = { "About", "1.7", "Languages" };
var visibilities = new Dictionary<string, ERemoteStoragePublishedFileVisibility>
{
    ["private"] = ERemoteStoragePublishedFileVisibility.k_ERemoteStoragePublishedFileVisibilityPrivate,
    ["unlisted"] = ERemoteStoragePublishedFileVisibility.k_ERemoteStoragePublishedFileVisibilityUnlisted
};
if (args.Length < 2 || !visibilities.TryGetValue(args[1], out var visibility))
{
    Console.WriteLine("Usage: dotnet run --project tools/Workshop -- <mod folder> <private|unlisted> [--description] [--dry-run]");
    return 2;
}
string mod = Path.GetFullPath(args[0]);
bool dryRun = args.Contains("--dry-run");
string about = Path.Combine(mod, "About"), idFile = Path.Combine(about, "PublishedFileId.txt"), preview = Path.Combine(about, "Preview.png");
XElement meta = XDocument.Load(Path.Combine(about, "About.xml")).Root;
if (new FileInfo(preview).Length >= 1024 * 1024) return Fail("Preview.png has to be smaller than 1 MB.");
string dll = Encoding.ASCII.GetString(File.ReadAllBytes(Path.Combine(mod, "1.7", "Assemblies", "NeighborColonies.dll")));
if (dll.Contains("SelfTestLoader")) return Fail("The DLL is a self-test build. Build it again without -p:SelfTest=true.");

string staging = Path.Combine(Path.GetTempPath(), "NeighborColonies-workshop-" + Guid.NewGuid().ToString("N"));
try
{
    CopyMod();
    foreach (string file in Directory.GetFiles(staging, "*", SearchOption.AllDirectories))
        Console.WriteLine("  " + Path.GetRelativePath(staging, file));
    if (dryRun) return 0;

    if (!SteamAPI.Init()) return Fail("Steam is not running, or this account does not own RimWorld.");
    try { return Upload(); }
    finally { SteamAPI.Shutdown(); }
}
finally
{
    if (Directory.Exists(staging)) Directory.Delete(staging, true);
}

void CopyMod()
{
    foreach (string folder in published)
    {
        foreach (string file in Directory.GetFiles(Path.Combine(mod, folder), "*", SearchOption.AllDirectories))
        {
            string target = Path.Combine(staging, Path.GetRelativePath(mod, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            File.Copy(file, target);
        }
    }
}

int Upload()
{
    AppId_t app = SteamUtils.GetAppID();
    bool isNew = !File.Exists(idFile);
    PublishedFileId_t id;
    if (isNew)
    {
        var created = Wait<CreateItemResult_t>(SteamUGC.CreateItem(app, EWorkshopFileType.k_EWorkshopFileTypeCommunity), 60);
        if (created.m_eResult != EResult.k_EResultOK) return Fail("Steam refused to create the item: " + created.m_eResult);
        id = created.m_nPublishedFileId;
        // Written at once, so that a failed upload is continued instead of creating a second item.
        File.WriteAllText(idFile, id.ToString());
        File.Copy(idFile, Path.Combine(staging, "About", "PublishedFileId.txt"), true);
    }
    else
    {
        id = new PublishedFileId_t(ulong.Parse(File.ReadAllText(idFile)));
    }

    UGCUpdateHandle_t update = SteamUGC.StartItemUpdate(app, id);
    bool ok = SteamUGC.SetItemVisibility(update, visibility)
        & SteamUGC.SetItemTitle(update, meta.Element("name").Value)
        & SteamUGC.SetItemTags(update, new List<string> { "Mod" }.Concat(meta.Element("supportedVersions").Elements().Select(v => v.Value)).ToList())
        & SteamUGC.SetItemPreview(update, preview)
        & SteamUGC.SetItemContent(update, staging);
    // Later edits to the description on the Workshop page are kept, unless asked otherwise.
    if (isNew || args.Contains("--description")) ok &= SteamUGC.SetItemDescription(update, meta.Element("description").Value.Trim());
    if (!ok) return Fail("Steam did not accept one of the item's fields.");
    var sent = Wait<SubmitItemUpdateResult_t>(SteamUGC.SubmitItemUpdate(update, isNew ? "First upload" : "Update"), 300);
    if (sent.m_eResult != EResult.k_EResultOK) return Fail("Upload failed: " + sent.m_eResult);

    // Ask Steam what it stored, rather than trusting what was sent.
    UGCQueryHandle_t query = SteamUGC.CreateQueryUGCDetailsRequest(new[] { id }, 1);
    SteamUGC.SetAllowCachedResponse(query, 0);
    var answer = Wait<SteamUGCQueryCompleted_t>(SteamUGC.SendQueryUGCRequest(query), 60);
    if (answer.m_eResult == EResult.k_EResultOK && SteamUGC.GetQueryUGCResult(query, 0, out SteamUGCDetails_t details))
        Console.WriteLine("Stored on Steam: " + details.m_eVisibility + ", \"" + details.m_rgchTitle + "\", " + details.m_rgchTags);
    else
        Console.WriteLine("Uploaded, but the stored visibility could not be read back: " + answer.m_eResult);
    SteamUGC.ReleaseQueryUGCRequest(query);

    Console.WriteLine("https://steamcommunity.com/sharedfiles/filedetails/?id=" + id);
    if (sent.m_bUserNeedsToAcceptWorkshopLegalAgreement)
        Console.WriteLine("Steam asks you to accept the Workshop terms: https://steamcommunity.com/sharedfiles/workshoplegalagreement");
    return 0;
}

static T Wait<T>(SteamAPICall_t call, int seconds)
{
    T result = default;
    bool done = false, failed = false;
    using var handler = CallResult<T>.Create((value, ioFailure) => { result = value; failed = ioFailure; done = true; });
    handler.Set(call);
    for (int i = 0; i < seconds * 20 && !done; i++)
    {
        SteamAPI.RunCallbacks();
        Thread.Sleep(50);
    }
    if (!done || failed) throw new IOException(done ? "Steam reported a connection failure." : "Steam did not answer in time.");
    return result;
}

static int Fail(string message)
{
    Console.WriteLine(message);
    return 1;
}
