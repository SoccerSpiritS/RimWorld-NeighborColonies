using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace NeighborColonies
{
    public class ServerException : Exception
    {
        public readonly HttpStatusCode Status;
        public ServerException(HttpStatusCode status) : base("The server answered " + (int)status + ".") { Status = status; }
    }

    /// <summary>Talks to the server in /server. Runs on background threads, so nothing here may touch the game.</summary>
    public static class SharingClient
    {
        public const int MaxBytes = 4 * 1024 * 1024;
        private static readonly Regex FileName = new Regex("^(c|u)-([0-9a-f]{32})-([a-z0-9-]{1,100})\\.rwcolony$");

        public static Uri Server = new Uri("https://neighbor-colonies.rimneighbors.workers.dev");

        public class Colony
        {
            public string Id { get; set; }
            public string Author { get; set; }
            public string Hash { get; set; }
            public string UpdatedAt { get; set; }
        }

        private class ColonyList
        {
            public List<Colony> Colonies { get; set; }
        }

        public class RefreshRequest
        {
            public string Folder;
            public string OwnAuthor;
            public bool Public;
            public int MaxPublic;
            public List<string> Codes;
            public HashSet<string> Blocked;
            public HashSet<string> Followed;
        }

        public class RefreshResult
        {
            public int Total;
            public int UnknownCodes;
            public readonly List<string> Problems = new List<string>();
        }

        private class Answer
        {
            public HttpStatusCode Status;
            public byte[] Body;
            public string Hash;
            public string Author;
        }

        private static readonly HttpClient Http = new HttpClient(new SocketsHttpHandler
        {
            // A redirect could carry the colony or the key to some other address.
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(10)
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
            MaxResponseContentBufferSize = MaxBytes
        };

        /// <summary>The public id of an installation. Others use it to block everything from one person.</summary>
        public static string AuthorOf(string ownerKey) => Hash(Encoding.UTF8.GetBytes("author:" + ownerKey)).Substring(0, 32);

        /// <summary>Opens the unlisted colony of a person, wherever it is. The server derives the same code from the key.</summary>
        public static string CodeOf(string ownerKey) => Hash(Encoding.UTF8.GetBytes("code:" + ownerKey)).Substring(0, 32);

        public static bool IsCode(string text) => text != null && Regex.IsMatch(text, "^[0-9a-f]{32}$");

        /// <summary>Author and, for unlisted colonies, code of a downloaded file. The file name is the only place where they are kept.</summary>
        public static bool TryReadName(string fileName, out string author, out string code)
        {
            Match m = FileName.Match(fileName);
            author = m.Success ? m.Groups[2].Value : null;
            code = m.Success && m.Groups[1].Value == "u" ? m.Groups[3].Value : null;
            return m.Success;
        }

        public static async Task<List<Colony>> List()
        {
            Answer answer = await Send(HttpMethod.Get, "colonies", 10).ConfigureAwait(false);
            var list = JsonSerializer.Deserialize<ColonyList>(answer.Body, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            // Ids and authors become file names, so anything unexpected is dropped.
            return (list?.Colonies ?? new List<Colony>()).Where(c => c?.Id != null && c.Author != null && c.Hash != null
                && Regex.IsMatch(c.Id, "^[a-z0-9-]{1,100}$") && IsCode(c.Author) && Regex.IsMatch(c.Hash, "^[0-9a-f]{64}$")).ToList();
        }

        public static Task Upload(string ownerKey, Snapshot snapshot, bool unlisted)
        {
            byte[] body;
            using (var buffer = new MemoryStream())
            {
                SnapshotFiles.Write(snapshot, buffer);
                body = buffer.ToArray();
            }
            if (body.Length > MaxBytes) throw new InvalidDataException("The colony is larger than 4 MB.");
            return Send(HttpMethod.Put, "colonies/" + snapshot.Id, 60, body, ownerKey, unlisted ? "unlisted" : "public");
        }

        public static Task Delete(string ownerKey, string id) => Send(HttpMethod.Delete, "colonies/" + id, 10, null, ownerKey);

        public static async Task<bool> CodeWorks(string code)
        {
            try
            {
                await Send(HttpMethod.Get, "shared/" + code, 60).ConfigureAwait(false);
                return true;
            }
            catch (ServerException e) when (e.Status == HttpStatusCode.NotFound)
            {
                return false;
            }
        }

        /// <summary>Makes the folder match the server. Throws before deleting anything if the server cannot be reached.</summary>
        public static async Task<RefreshResult> Refresh(RefreshRequest request)
        {
            var result = new RefreshResult();
            Directory.CreateDirectory(request.Folder);
            var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (request.Public || request.Followed.Count > 0)
            {
                ILookup<bool, Colony> others = (await List().ConfigureAwait(false))
                    .Where(c => c.Author != request.OwnAuthor && !request.Blocked.Contains(c.Author)).ToLookup(c => request.Followed.Contains(c.Author));
                foreach (Colony colony in others[true].Concat(others[false].Take(request.Public ? request.MaxPublic : 0)))
                {
                    string path = Path.Combine(request.Folder, "c-" + colony.Author + "-" + colony.Id + SnapshotFiles.Extension);
                    keep.Add(path);
                    try
                    {
                        if (HashOf(path) != colony.Hash)
                        {
                            Answer answer = await Send(HttpMethod.Get, "colonies/" + colony.Id, 60).ConfigureAwait(false);
                            if (Hash(answer.Body) != colony.Hash) throw new InvalidDataException("The file is not the listed one yet.");
                            Save(path, answer.Body, colony.Id);
                        }
                    }
                    catch (Exception e)
                    {
                        result.Problems.Add(colony.Id + ": " + e.Message);
                    }
                }
            }
            foreach (string code in request.Codes)
            {
                string old = Directory.GetFiles(request.Folder, "u-*-" + code + SnapshotFiles.Extension).FirstOrDefault();
                try
                {
                    Answer answer = await Send(HttpMethod.Get, "shared/" + code, 60, knownHash: old == null ? null : HashOf(old)).ConfigureAwait(false);
                    if (!IsCode(answer.Author)) throw new InvalidDataException("The answer names no author.");
                    if (answer.Author == request.OwnAuthor || request.Blocked.Contains(answer.Author)) continue;
                    string path = Path.Combine(request.Folder, "u-" + answer.Author + "-" + code + SnapshotFiles.Extension);
                    keep.Add(path);
                    if (answer.Status == HttpStatusCode.NoContent) continue;
                    if (Hash(answer.Body) != answer.Hash) throw new InvalidDataException("The file is damaged.");
                    Save(path, answer.Body, null);
                }
                catch (ServerException e) when (e.Status == HttpStatusCode.NotFound)
                {
                    result.UnknownCodes++;
                }
                catch (Exception e)
                {
                    if (old != null) keep.Add(old);
                    // The code itself is a secret between friends and stays out of the log.
                    result.Problems.Add("unlisted colony: " + e.Message);
                }
            }
            foreach (string path in Directory.GetFiles(request.Folder, "*" + SnapshotFiles.Extension))
            {
                if (keep.Contains(path)) continue;
                if (!TryReadName(Path.GetFileName(path), out string author, out string code) || !request.Followed.Contains(author)
                    || request.Blocked.Contains(author) || code != null && !request.Codes.Contains(code)
                    // Someone who has moved is not gone. Only the new place counts, once it has arrived here.
                    || keep.Any(other => TryReadName(Path.GetFileName(other), out string owner, out _) && owner == author && File.Exists(other)))
                {
                    File.Delete(path);
                    continue;
                }
                // The last version of a followed colony stays, whatever happens to it on the server.
                keep.Add(path);
                if (code != null) continue;
                try
                {
                    await UpdateMissing(path, author).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    result.Problems.Add("followed colony: " + e.Message);
                }
            }
            result.Total = keep.Count(File.Exists);
            return result;
        }

        /// <summary>The list only holds the newest colonies, so one that is missing there can still be on the server.</summary>
        private static async Task UpdateMissing(string path, string author)
        {
            string id = FileName.Match(Path.GetFileName(path)).Groups[3].Value;
            try
            {
                Answer answer = await Send(HttpMethod.Get, "colonies/" + id, 60, knownHash: HashOf(path)).ConfigureAwait(false);
                if (answer.Status == HttpStatusCode.NoContent || answer.Author != author) return;
                if (Hash(answer.Body) != answer.Hash) throw new InvalidDataException("The file is damaged.");
                Save(path, answer.Body, id);
            }
            catch (ServerException e) when (e.Status == HttpStatusCode.NotFound)
            {
            }
        }

        private static void Save(string path, byte[] data, string id)
        {
            Snapshot snapshot = SnapshotFiles.Read(new MemoryStream(data));
            if (id != null && snapshot.Id != id) throw new InvalidDataException("The file belongs to another colony.");
            File.WriteAllBytes(path + ".tmp", data);
            File.Move(path + ".tmp", path, true);
        }

        private static async Task<Answer> Send(HttpMethod method, string path, int seconds, byte[] body = null, string ownerKey = null,
            string visibility = null, string knownHash = null)
        {
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(seconds)))
            using (var request = new HttpRequestMessage(method, new Uri(Server, "/v2/" + path)))
            {
                if (ownerKey != null) request.Headers.Add("X-Owner-Key", ownerKey);
                if (visibility != null) request.Headers.Add("X-Visibility", visibility);
                if (knownHash != null) request.Headers.Add("X-Known-Hash", knownHash);
                if (body != null) request.Content = new ByteArrayContent(body);
                try
                {
                    using (HttpResponseMessage response = await Http.SendAsync(request, timeout.Token).ConfigureAwait(false))
                    {
                        if (!response.IsSuccessStatusCode) throw new ServerException(response.StatusCode);
                        return new Answer
                        {
                            Status = response.StatusCode,
                            Body = await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false),
                            Hash = Header(response, "X-Colony-Hash"),
                            Author = Header(response, "X-Colony-Author")
                        };
                    }
                }
                catch (OperationCanceledException)
                {
                    throw new TimeoutException("The server did not answer in time.");
                }
            }
        }

        private static string Header(HttpResponseMessage response, string name) =>
            response.Headers.TryGetValues(name, out IEnumerable<string> values) ? values.FirstOrDefault() : null;

        private static string HashOf(string path) => File.Exists(path) ? Hash(File.ReadAllBytes(path)) : null;

        private static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
    }
}
