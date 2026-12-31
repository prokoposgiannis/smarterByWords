#:package SkiaSharp@3.*
#:property PublishAot=false

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using SkiaSharp;

var root = AppContext.GetData("EntryPointFileDirectoryPath") as string ?? Directory.GetCurrentDirectory();
var json = new JsonSerializerOptions
{
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = true,
    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
};

T Load<T>(string relative) => JsonSerializer.Deserialize<T>(File.ReadAllText(Path.Combine(root, relative)), json)!;
void Save<T>(string relative, T value) => File.WriteAllText(Path.Combine(root, relative), JsonSerializer.Serialize(value, json) + "\n");

var words = Load<List<Entry>>("data/words.json");
var state = Load<State>("data/state.json");
var outDir = Path.Combine(root, "out");
Directory.CreateDirectory(outDir);
var renderer = new Renderer(Path.Combine(root, "assets"));

if (args.Contains("--buffer-check"))
{
    var checkSecrets = LoadSecrets();
    RequireBufferApiKey(checkSecrets);
    using var checkHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
    var checkBuffer = new Buffer(checkHttp, checkSecrets);
    await checkBuffer.Connect();
    Console.WriteLine($"Buffer: το κλειδί δουλεύει και βλέπει το @{Buffer.InstagramName}. Δεν δημοσιεύτηκε τίποτα.");
    Console.WriteLine(checkBuffer.TikTokProblem is { } problem ? $"TikTok: {problem}" : checkBuffer.TikTokChannel is null ? "TikTok: δεν είναι συνδεδεμένο στο Buffer." : "TikTok: είναι συνδεδεμένο στο Buffer.");
    return;
}

if (args.Contains("--sync"))
{
    await SyncSite();
    return;
}

if (args.Contains("--all"))
{
    var allDir = Path.Combine(outDir, "all");
    Directory.CreateDirectory(allDir);
    foreach (var old in Directory.EnumerateFiles(allDir, "*.jpg")) File.Delete(old);
    var paged = words.AsParallel().AsOrdered().WithDegreeOfParallelism(Math.Max(1, Environment.ProcessorCount / 2)).Select(w =>
    {
        var name = Path.Combine(allDir, $"{w.Id:D3}-{w.Word.ToLowerInvariant()}");
        var story = renderer.Render(w, $"{name}-story", Format.Story).Count;
        var post = renderer.Render(w, $"{name}-post", Format.Post).Count;
        var video = renderer.VideoPages(w);
        return story + post + video > 3 ? $"#{w.Id} {w.Word}: story {story}, post {post}, βίντεο {video}" : null;
    }).OfType<string>().ToList();
    Console.WriteLine($"{words.Count} λέξεις, story και post, στο {allDir}");
    Console.WriteLine($"Με πάνω από μία σελίδα: {paged.Count}\n{string.Join("\n", paged)}");
    return;
}

var idArg = Array.IndexOf(args, "--id");
if (idArg >= 0)
{
    var id = int.Parse(args[idArg + 1]);
    var chosen = words.FirstOrDefault(w => w.Id == id) ?? throw new ArgumentException($"Δεν υπάρχει λέξη με id {id}");
    RenderOnly(chosen);
    return;
}

const int MinWeekWords = 5;

var word = NextWord(words, state.LastPublishedId);
if (!args.Contains("--publish"))
{
    RenderOnly(word);
    return;
}

var dryRun = args.Contains("--dry-run");
var config = Load<Config>("config.json");
var today = DateOnly.FromDateTime(DateTime.Now);

var tiktokWord = state.Tiktok.Date >= today ? null : NextWord(words, state.Tiktok.LastPublishedId);

var sunday = today.AddDays(-(int)today.DayOfWeek);
var weekIsDue = today <= sunday.AddDays(2) && !(state.Week.Date >= sunday);

Secrets? secrets = null;
if (!dryRun)
{
    secrets = LoadSecrets();
    RequireWordsApiKey(secrets);
    RequireBufferApiKey(secrets);
}

using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
var buffer = new Buffer(http, secrets!);

if (state.History.LastOrDefault() is { InstagramStory: true } done && done.Id == state.LastPublishedId && done.Date >= today)
{
    Console.WriteLine($"Η σημερινή λέξη (#{done.Id}) έχει ήδη βγει. Η επόμενη είναι η #{word.Id} {word.Word}.");
    if (dryRun || (tiktokWord is null && !weekIsDue)) return;
    await buffer.Connect();
    if (!(await PublishTikTokIfConnected() & await PublishWeekIfDue())) Unfinished();
    return;
}

var historyEntry = state.History.LastOrDefault() is { } last && last.Id == word.Id ? last : null;
var onSite = state.History.Any(h => h.Id == word.Id && h.Site);

var previousEntry = historyEntry is null ? state.History.LastOrDefault() : state.History.SkipLast(1).LastOrDefault();
var previousWord = words.FirstOrDefault(w => w.Id == previousEntry?.Id);

foreach (var old in Directory.EnumerateFiles(outDir).Where(f => Regex.IsMatch(Path.GetFileName(f), @"^\d+(-(story|post)(-\d+)?)?\.(jpg|mp4)$|^week-\d+\.jpg$")))
    File.Delete(old);

Console.WriteLine($"Story: #{word.Id} {word.Word}");
var storyPaths = renderer.Render(word, Path.Combine(outDir, $"{word.Id}-story"), Format.Story);

if (previousWord is not null) Console.WriteLine($"Reel: #{previousWord.Id} {previousWord.Word}");

if (dryRun)
{
    Console.WriteLine(historyEntry is { Site: true } ? "Site: έχει ήδη ενημερωθεί."
        : onSite ? $"Site: η λέξη υπάρχει ήδη, θα άλλαζε μόνο η λέξη της ημέρας στο {config.ApiUrl}."
        : $"Site: η λέξη θα έμπαινε στο {config.ApiUrl} ως λέξη της ημέρας.");
    Console.WriteLine($"Instagram: θα ανέβαινε story: {string.Join(", ", storyPaths)}");
    if (previousWord is not null)
        Console.WriteLine($"Instagram: θα ανέβαινε Reel: {RenderVideo(previousWord)}\n---\n{ReelCaption(previousWord)}\n---");
    if (weekIsDue && WeekWords([word]) is { Count: >= MinWeekWords } week)
        Console.WriteLine($"Instagram: θα ανέβαινε το post της εβδομάδας: {string.Join(", ", RenderWeek(week))}\n---\n{WeekCaption(week)}\n---");
    Console.WriteLine(tiktokWord is null ? "TikTok: το σημερινό βίντεο έχει ήδη βγει."
        : $"TikTok (αν είναι συνδεδεμένο στο Buffer): θα ανέβαινε η #{tiktokWord.Id} {tiktokWord.Word}: {RenderVideo(tiktokWord)}\n---\n{TikTokCaption(tiktokWord)}\n---");
    return;
}

await buffer.Connect();

var site = new Site(http, config, secrets!);
if (historyEntry is { Site: true })
{
    Console.WriteLine("Site: έχει ήδη ενημερωθεί.");
}
else
{
    if (!onSite) await site.PutWord(word, today);
    await site.PutWordOfTheDay(word.Id, today);
    Console.WriteLine(onSite ? "Site: η λέξη υπάρχει ήδη, άλλαξε μόνο η λέξη της ημέρας." : "Site: η λέξη δημοσιεύτηκε.");

    historyEntry = new HistoryEntry { Date = today, Id = word.Id, Site = true };
    state.History.Add(historyEntry);
    Save("data/state.json", state);
}

var allOk = historyEntry.InstagramStory || await Attempt("Instagram story", PublishStory);
if (previousWord is not null) allOk &= previousEntry!.InstagramPost || await Attempt("Instagram Reel", PublishReel);
var instagramOk = allOk;
if (instagramOk)
{
    state.LastPublishedId = word.Id;
    Save("data/state.json", state);
}
allOk &= await PublishTikTokIfConnected();
if (instagramOk) allOk &= await PublishWeekIfDue();
if (!allOk) Unfinished();

void Unfinished()
{
    Console.WriteLine("Η δημοσίευση δεν ολοκληρώθηκε.");
    Environment.ExitCode = 1;
}

async Task<bool> PublishTikTokIfConnected()
{
    if (buffer.TikTokProblem is not null)
    {
        Console.WriteLine($"TikTok: απέτυχε ({buffer.TikTokProblem})");
        return false;
    }
    if (buffer.TikTokChannel is null) Console.WriteLine("TikTok: δεν είναι συνδεδεμένο στο Buffer, το προσπερνάω.");
    return buffer.TikTokChannel is null || tiktokWord is null || await Attempt("TikTok", PublishTikTok);
}

async Task<bool> PublishWeekIfDue()
{
    var week = WeekWords([]);
    return !weekIsDue || week.Count < MinWeekWords || await Attempt("Post της εβδομάδας", () => PublishWeek(week));
}

async Task PublishWeek(List<Entry> week)
{
    var part = $"week-{sunday:yyyy-MM-dd}";
    await PublishThroughBuffer(state.Week.Pending, part, () => buffer.CreateCarousel(RenderWeek(week), WeekCaption(week)));
    state.Week.Pending.Remove(part);
    state.Week.Date = sunday;
    Console.WriteLine($"Instagram: το post της εβδομάδας δημοσιεύτηκε ({week.Count} λέξεις).");
}

List<Entry> WeekWords(List<Entry> alsoToday) =>
    state.History.Where(h => h.Site && h.Date > sunday.AddDays(-7) && h.Date <= sunday)
        .Select(h => words.FirstOrDefault(w => w.Id == h.Id)).OfType<Entry>()
        .Concat(today == sunday ? alsoToday : []).DistinctBy(w => w.Id).TakeLast(7).ToList();

List<string> RenderWeek(List<Entry> week) => renderer.RenderWeek(week, sunday, Path.Combine(outDir, "week"));

async Task<bool> Attempt(string name, Func<Task> publish)
{
    try
    {
        await publish();
        Save("data/state.json", state);
        return true;
    }
    catch (Exception e)
    {
        Console.WriteLine($"{name}: απέτυχε ({e.Message})");
        return false;
    }
}

async Task PublishThroughBuffer(Dictionary<string, string> posts, string part, Func<Task<string>> create)
{
    if (!posts.TryGetValue(part, out var postId))
    {
        postId = await create();
        posts[part] = postId;
        Save("data/state.json", state);
    }
    if (await buffer.WaitUntilSent(postId) is { } error)
    {
        posts.Remove(part);
        Save("data/state.json", state);
        throw new InvalidOperationException(error);
    }
}

async Task PublishStory()
{
    while (historyEntry.StoryPagesPublished < storyPaths.Count)
    {
        var page = historyEntry.StoryPagesPublished;
        await PublishThroughBuffer(historyEntry.BufferPosts, $"story-{page + 1}", () => buffer.CreateStory(storyPaths[page]));
        historyEntry.StoryPagesPublished++;
        Save("data/state.json", state);
    }
    historyEntry.InstagramStory = true;
    Console.WriteLine($"Instagram: το story δημοσιεύτηκε (σελίδες: {storyPaths.Count}).");
}

async Task PublishReel()
{
    await PublishThroughBuffer(previousEntry!.BufferPosts, "post", () => buffer.CreateReel(RenderVideo(previousWord!), ReelCaption(previousWord!)));
    previousEntry!.InstagramPost = true;
    Console.WriteLine($"Instagram: το Reel δημοσιεύτηκε (#{previousWord!.Id} {previousWord.Word}).");
}

async Task PublishTikTok()
{
    var part = $"tiktok-{tiktokWord!.Id}";
    await PublishThroughBuffer(state.Tiktok.Pending, part, () => buffer.CreateTikTok(RenderVideo(tiktokWord), TikTokCaption(tiktokWord)));
    state.Tiktok.Pending.Remove(part);
    state.Tiktok.LastPublishedId = tiktokWord.Id;
    state.Tiktok.Date = today;
    Console.WriteLine($"TikTok: δημοσιεύτηκε η #{tiktokWord.Id} {tiktokWord.Word}.");
}

static void RequireBufferApiKey(Secrets value)
{
    if (string.IsNullOrWhiteSpace(value.BufferApiKey) || value.BufferApiKey.StartsWith('<'))
        throw new InvalidOperationException("Λείπει το bufferApiKey από το secrets.json.");
}

static void RequireWordsApiKey(Secrets value)
{
    if (string.IsNullOrWhiteSpace(value.WordsApiKey) || value.WordsApiKey.StartsWith('<'))
        throw new InvalidOperationException("Λείπει το wordsApiKey από το secrets.json.");
}

async Task SyncSite()
{
    var secrets = LoadSecrets();
    RequireWordsApiKey(secrets);
    using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(1) };
    var site = new Site(http, Load<Config>("config.json"), secrets);
    var published = state.History.Where(h => h.Site).ToList();

    var count = 0;
    foreach (var entry in published.DistinctBy(h => h.Id))
    {
        if (words.FirstOrDefault(w => w.Id == entry.Id) is not { } word)
        {
            Console.WriteLine($"Η #{entry.Id} δεν υπάρχει πια στο words.json, την προσπερνάω.");
            continue;
        }
        await site.PutWord(word, entry.Date);
        count++;
    }
    if (published.LastOrDefault() is { } last) await site.PutWordOfTheDay(last.Id, last.Date);
    Console.WriteLine($"Site: στάλθηκαν {count} λέξεις.");
}

Secrets LoadSecrets() => File.Exists(Path.Combine(root, "secrets.json"))
    ? Load<Secrets>("secrets.json")
    : throw new InvalidOperationException("Λείπει το secrets.json.");

string RenderVideo(Entry w)
{
    var path = Path.Combine(outDir, $"{w.Id}.mp4");
    renderer.RenderVideo(w, path, Encoder());
    return path;
}

string Encoder()
{
    var source = Path.Combine(root, "encode.swift");
    var binary = Path.Combine(outDir, "encode");
    if (File.Exists(binary) && File.GetLastWriteTimeUtc(binary) > File.GetLastWriteTimeUtc(source)) return binary;
    using var build = Process.Start("swiftc", ["-O", source, "-o", binary]);
    build.WaitForExit();
    return build.ExitCode == 0 ? binary : throw new InvalidOperationException("Το encode.swift δεν έγινε compile.");
}

static string Question(Entry w) => $"Ξέρεις τι σημαίνει «{w.Word}»;";

static string TikTokCaption(Entry w) => $"{Question(w)}\n\n{Hashtags(w)}";

static string ReelCaption(Entry w)
{
    var definition = Regex.Replace(w.Definition, @"\s+(?=\[\d+\])", "\n");
    return string.Join("\n\n", new[] { Question(w), definition, w.Note, Hashtags(w) }.Where(p => !string.IsNullOrWhiteSpace(p)));
}

static string WeekCaption(List<Entry> week) =>
    $"Πόσες από τις {week.Count} ήξερες; Γράψε μας ποια σου έκανε εντύπωση.\n\n"
    + string.Join("\n", week.Select((w, i) => $"{i + 1}. {w.Word}"))
    + "\n\n#λέξειςτηςεβδομάδας #ελληνικά #ελληνικήγλώσσα #λεξιλόγιο";

static string Hashtags(Entry w) =>
    $"#{w.Word.ToLowerInvariant().Replace(" ", "")} #λέξητηςημέρας #ελληνικά #ελληνικήγλώσσα #λεξιλόγιο";

void RenderOnly(Entry w)
{
    List<string> images =
    [
        .. renderer.Render(w, Path.Combine(outDir, $"{w.Id}-story"), Format.Story),
        .. renderer.Render(w, Path.Combine(outDir, $"{w.Id}-post"), Format.Post),
    ];
    Console.WriteLine($"#{w.Id} {w.Word}\n{string.Join("\n", images)}");
    if (args.Contains("--video")) Console.WriteLine($"Βίντεο -> {RenderVideo(w)}");
}

static Entry NextWord(List<Entry> words, int? lastId)
{
    var i = lastId is null ? -1 : words.FindIndex(w => w.Id == lastId);
    return words[(i + 1) % words.Count];
}

record Entry(int Id, string Word, string Definition, string? Note, string? Source);
record Config(string ApiUrl);

enum Format { Story, Post }

class State
{
    public int? LastPublishedId { get; set; }
    public TikTokState Tiktok { get; set; } = new();
    public WeekState Week { get; set; } = new();
    public List<HistoryEntry> History { get; set; } = [];
}

class WeekState
{
    public DateOnly? Date { get; set; }
    public Dictionary<string, string> Pending { get; set; } = [];
}

class TikTokState
{
    public int? LastPublishedId { get; set; }
    public DateOnly? Date { get; set; }
    public Dictionary<string, string> Pending { get; set; } = [];
}

class HistoryEntry
{
    public DateOnly Date { get; set; }
    public int Id { get; set; }
    public bool Site { get; set; }
    public bool InstagramStory { get; set; }
    public int StoryPagesPublished { get; set; }
    public bool InstagramPost { get; set; }
    public Dictionary<string, string> BufferPosts { get; set; } = [];
}

class Secrets
{
    public string? WordsApiKey { get; set; }
    public string BufferApiKey { get; set; } = "";
}

class Site(HttpClient http, Config config, Secrets secrets)
{
    static string Api(Config config) => $"{config.ApiUrl.TrimEnd('/')}/api/words";

    public Task PutWord(Entry word, DateOnly publishedOn) =>
        Put($"{Api(config)}/{word.Id}", Json(new { word.Word, word.Definition, word.Note, word.Source, PublishedOn = publishedOn }));

    public Task PutWordOfTheDay(int id, DateOnly date) => Put($"{Api(config)}/today", Json(new { WordId = id, Date = date }));

    static StringContent Json<T>(T value) =>
        new(JsonSerializer.Serialize(value, JsonSerializerOptions.Web), Encoding.UTF8, "application/json");

    async Task Put(string url, HttpContent content)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, url) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secrets.WordsApiKey);
        using var response = await http.SendAsync(request);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Site API {(int)response.StatusCode} στο {url}: {await response.Content.ReadAsStringAsync()}");
    }
}

class Buffer(HttpClient http, Secrets secrets)
{
    public const string InstagramName = "smarter_bywords";
    const string Api = "https://api.buffer.com";
    const string Uploads = "https://uploads.buffer.com/uploads";

    string _organizationId = "";
    string _instagramChannel = "";

    public string? TikTokChannel { get; private set; }
    public string? TikTokProblem { get; private set; }

    public async Task Connect()
    {
        var organizations = (await Send("query { account { organizations { id } } }", new { }))["account"]!["organizations"]!.AsArray();
        foreach (var organization in organizations)
        {
            var id = organization!["id"]!.ToString();
            var channels = (await Send(
                "query($input: ChannelsInput!) { channels(input: $input) { id name service type isDisconnected isLocked } }",
                new { input = new { organizationId = id } }))["channels"]!.AsArray();

            var instagram = channels.FirstOrDefault(c => c!["service"]!.ToString() == "instagram" && c["name"]!.ToString() == InstagramName);
            if (instagram is null) continue;
            if (instagram["type"]!.ToString() == "profile")
                throw new InvalidOperationException($"Το Buffer βλέπει το @{InstagramName} ως προσωπικό λογαριασμό.");

            _organizationId = id;
            _instagramChannel = Usable(instagram, "Instagram");
            var tiktok = channels.FirstOrDefault(c => c!["service"]!.ToString() == "tiktok");
            try { TikTokChannel = tiktok is null ? null : Usable(tiktok, "TikTok"); }
            catch (InvalidOperationException e) { TikTokProblem = e.Message; }
            return;
        }
        throw new InvalidOperationException($"Το @{InstagramName} δεν είναι συνδεδεμένο στο Buffer.");
    }

    static string Usable(JsonNode channel, string name) =>
        channel["isDisconnected"]!.GetValue<bool>() || channel["isLocked"]!.GetValue<bool>()
            ? throw new InvalidOperationException($"Το {name} έχει αποσυνδεθεί ή κλειδωθεί στο Buffer.")
            : channel["id"]!.ToString();

    public async Task<string> CreateStory(string imagePath) =>
        await Create(_instagramChannel, "", [new { image = new { id = await Upload(imagePath) } }],
            new { instagram = new { type = "story", shouldShareToFeed = false } });

    public async Task<string> CreateCarousel(List<string> imagePaths, string caption)
    {
        var images = new List<object>();
        foreach (var path in imagePaths) images.Add(new { image = new { id = await Upload(path) } });
        return await Create(_instagramChannel, caption, images, new { instagram = new { type = "post", shouldShareToFeed = true } });
    }

    public async Task<string> CreateReel(string videoPath, string caption) =>
        await Create(_instagramChannel, caption, [new { video = new { id = await Upload(videoPath) } }],
            new { instagram = new { type = "reel", shouldShareToFeed = true } });

    public async Task<string> CreateTikTok(string videoPath, string caption) =>
        await Create(TikTokChannel!, caption, [new { video = new { id = await Upload(videoPath) } }], null);

    async Task<string> Create(string channelId, string text, List<object> assets, object? metadata)
    {
        var input = new { channelId, text, assets, metadata, schedulingType = "automatic", mode = "shareNow" };
        var result = (await Send("""
            mutation($input: CreatePostInput!) {
              createPost(input: $input) {
                ... on PostActionSuccess { post { id } }
                ... on MutationError { message }
              }
            }
            """, new { input }))["createPost"];
        return result?["post"]?["id"]?.ToString() ?? throw new InvalidOperationException($"Buffer: {result?["message"]}");
    }

    public async Task<string?> WaitUntilSent(string postId)
    {
        for (var attempt = 0; attempt < 36; attempt++)
        {
            var post = (await Send("query($input: PostInput!) { post(input: $input) { status error { message } } }",
                new { input = new { id = postId } }))["post"]!;
            switch (post["status"]!.ToString())
            {
                case "sent": return null;
                case "error": return $"Buffer: {post["error"]?["message"] ?? "άγνωστο σφάλμα"}";
            }
            await Task.Delay(TimeSpan.FromSeconds(5));
        }
        throw new TimeoutException("το Buffer δεν έχει τελειώσει ακόμα");
    }

    async Task<string> Upload(string path)
    {
        var file = await File.ReadAllBytesAsync(path);
        using var request = new HttpRequestMessage(HttpMethod.Post, Uploads) { Content = new ByteArrayContent(file) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/offset+octet-stream");
        request.Headers.Add("Tus-Resumable", "1.0.0");
        request.Headers.Add("Upload-Length", file.Length.ToString());
        request.Headers.Add("Upload-Metadata", $"filename {Base64(Path.GetFileName(path))},organizationId {Base64(_organizationId)}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secrets.BufferApiKey);
        using var response = await http.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"Buffer upload {(int)response.StatusCode}: {body}");
        return JsonNode.Parse(body)!["id"]!.ToString();
    }

    static string Base64(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));

    async Task<JsonNode> Send(string query, object variables)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Api)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { query, variables }), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secrets.BufferApiKey);
        using var response = await http.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"Buffer API {(int)response.StatusCode}: {body}");
        var json = JsonNode.Parse(body)!;
        return json["errors"] is JsonArray { Count: > 0 } errors
            ? throw new InvalidOperationException($"Buffer API: {errors[0]!["message"]}")
            : json["data"]!;
    }
}

static class Soundtrack
{
    const int Rate = 44100;
    const double MusicLoudness = 0.13;

    public static void Write(string path, string musicDir, int wordId, double seconds)
    {
        var mix = new float[(int)(seconds * Rate) * 2];
        var beats = Directory.Exists(musicDir)
            ? Directory.EnumerateFiles(musicDir).Where(f => Regex.IsMatch(f, @"\.(mp3|wav|m4a|aif|aiff)$", RegexOptions.IgnoreCase)).Order(StringComparer.Ordinal).ToList()
            : [];
        if (beats.Count > 0) AddMusic(mix, Decode(beats[wordId % beats.Count], path + ".music.wav"));

        using var file = new BinaryWriter(File.Create(path));
        file.Write("RIFF"u8); file.Write(36 + mix.Length * 2); file.Write("WAVEfmt "u8);
        file.Write(16); file.Write((short)1); file.Write((short)2); file.Write(Rate); file.Write(Rate * 4); file.Write((short)4); file.Write((short)16);
        file.Write("data"u8); file.Write(mix.Length * 2);
        foreach (var sample in mix) file.Write((short)(Math.Tanh(sample) * 28000));
    }

    static void AddMusic(float[] mix, short[] music)
    {
        const int window = Rate * 2;
        var levels = Enumerable.Range(0, music.Length / window)
            .Select(i => Math.Sqrt(music.AsSpan(i * window, window).ToArray().Average(v => v / 32768.0 * (v / 32768.0)))).ToList();
        if (levels.Count == 0) return;
        var typical = levels.Order().ElementAt(levels.Count / 2);
        var steady = Enumerable.Range(0, levels.Count).FirstOrDefault(i =>
            levels[i] >= typical * 0.8 && i + 10 <= levels.Count && levels.GetRange(i, 10).All(l => l >= typical * 0.5));
        var start = steady * window;
        var gain = (float)(MusicLoudness / Math.Max(typical, 0.01)) / 32768;

        var fadeIn = Rate / 10;
        var fadeOut = Rate * 3;
        for (var i = 0; i < mix.Length; i++)
        {
            var fade = Math.Min(1f, Math.Min((float)i / fadeIn, (float)(mix.Length - i) / fadeOut));
            mix[i] += music[(start + i) % music.Length] * gain * fade;
        }
    }

    static short[] Decode(string source, string temporary)
    {
        try
        {
            using var convert = Process.Start("afconvert", ["-f", "WAVE", "-d", $"LEI16@{Rate}", "-c", "2", source, temporary]);
            convert.WaitForExit();
            if (convert.ExitCode != 0) throw new InvalidOperationException($"Δεν διαβάζεται ο ήχος: {source}");
            var wav = File.ReadAllBytes(temporary);
            var data = 12;
            while (!wav.AsSpan(data, 4).SequenceEqual("data"u8)) data += 8 + BitConverter.ToInt32(wav, data + 4);
            var length = Math.Min(BitConverter.ToInt32(wav, data + 4), wav.Length - data - 8) / 4 * 4;
            return System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(wav.AsSpan(data + 8, length)).ToArray();
        }
        finally { File.Delete(temporary); }
    }
}

class Renderer
{
    const int W = 1080, H = 1920;
    const float MinTextSize = 44, MaxTextSize = 58, LineSpacing = 1.42f;
    const float TextMargin = 140;

    record Sheet(int Height, SKRect Paper, float LabelY, float WordY, float WordSize, float Top, float Bottom, float HandleY);

    static readonly Sheet PostSheet = new(1350, new SKRect(62, 66, W - 62, 1212), 170, 362, 190, 440, 1168, 1294);
    static readonly Sheet StorySheet = new(H, new SKRect(62, 210, W - 62, 1570), 330, 535, 205, 630, 1520, 1664);
    static readonly Sheet VideoSheet = new(H, new SKRect(62, 170, W - 62, 1430), 290, 490, 205, 580, 1385, 1518);

    static readonly SKColor Ink = SKColor.Parse("#141414");
    static readonly SKColor PaperEdge = SKColor.Parse("#F7F3EA");
    static readonly (SKColor Main, SKColor Back)[] Palette =
    [
        (SKColor.Parse("#FF4F8B"), SKColor.Parse("#FFC02E")),
        (SKColor.Parse("#19D3E6"), SKColor.Parse("#7B4DFF")),
        (SKColor.Parse("#C6F21D"), SKColor.Parse("#FF6A2B")),
        (SKColor.Parse("#FFC72E"), SKColor.Parse("#1E7BFF")),
        (SKColor.Parse("#B79BFF"), SKColor.Parse("#C6F21D")),
        (SKColor.Parse("#FF7F45"), SKColor.Parse("#12B5A6")),
    ];

    readonly SKTypeface _serif, _poster, _sans;
    readonly string _musicDir;
    readonly ConcurrentDictionary<int, Lazy<SKImage>> _concrete = new();

    public Renderer(string assetsDir)
    {
        _musicDir = Path.Combine(assetsDir, "music");
        _serif = LoadFont(assetsDir, "serif.ttf", "Georgia");
        _poster = LoadFont(assetsDir, "poster.ttf", "Impact");
        _sans = LoadFont(assetsDir, "sans.ttf", "Helvetica Neue");
    }

    static SKTypeface LoadFont(string dir, string file, string family)
    {
        var path = Path.Combine(dir, file);
        var tf = File.Exists(path) ? SKTypeface.FromFile(path) : SKTypeface.FromFamilyName(family);
        if (tf is null || !tf.ContainsGlyphs("Ωωάΐ"))
            throw new InvalidOperationException($"Η γραμματοσειρά {family} ({file}) δεν έχει ελληνικούς χαρακτήρες.");
        return tf;
    }

    public List<string> Render(Entry word, string pathPrefix, Format format)
    {
        var sheet = format == Format.Post ? PostSheet : StorySheet;
        using var font = new SKFont(_serif);
        var pages = Paginate(word.Definition, font, sheet);
        using var surface = SKSurface.Create(new SKImageInfo(W, sheet.Height));

        var paths = new List<string>();
        for (var i = 0; i < pages.Count; i++)
        {
            DrawWall(surface.Canvas, word, sheet);
            DrawPoster(surface.Canvas, word, sheet, i, pages.Count);
            DrawLines(surface.Canvas, pages[i], font, sheet);

            using var image = surface.Snapshot();
            using var data = image.Encode(SKEncodedImageFormat.Jpeg, 92);
            paths.Add($"{pathPrefix}-{i + 1}.jpg");
            File.WriteAllBytes(paths[^1], data.ToArray());
        }
        return paths;
    }

    public List<string> RenderWeek(List<Entry> words, DateOnly lastDay, string pathPrefix)
    {
        using var surface = SKSurface.Create(new SKImageInfo(W, PostSheet.Height));
        using var font = new SKFont(_serif);
        var paths = new List<string>();

        Card(words[3], c => DrawWeekCover(c, words, lastDay));
        for (var i = 0; i < words.Count; i++)
        {
            var (word, number) = (words[i], i + 1);
            var lines = Paginate(FirstPage(word.Definition, font), font, PostSheet)[0];
            Card(word, c =>
            {
                DrawPoster(c, word, PostSheet, i, 1, $"{number} / {words.Count}");
                DrawLines(c, lines, font, PostSheet);
            });
        }
        Card(words[4], c => DrawWeekEnd(c, words));
        return paths;

        void Card(Entry word, Action<SKCanvas> draw)
        {
            DrawWall(surface.Canvas, word, PostSheet);
            draw(surface.Canvas);
            using var image = surface.Snapshot();
            using var data = image.Encode(SKEncodedImageFormat.Jpeg, 92);
            paths.Add($"{pathPrefix}-{paths.Count + 1}.jpg");
            File.WriteAllBytes(paths[^1], data.ToArray());
        }
    }

    static string FirstPage(string definition, SKFont font)
    {
        var sentences = Regex.Split(definition, @"(?<=[.;!])\s+(?=[\p{Lu}(\[«""])|\s+(?=\[\d+\])");
        var count = sentences.Length;
        while (count > 1 && Paginate(string.Join(" ", sentences.Take(count)), font, PostSheet).Count > 1) count--;
        return string.Join(" ", sentences.Take(count));
    }

    void DrawWeekCover(SKCanvas c, List<Entry> words, DateOnly lastDay)
    {
        DrawPaper(c, new SKRect(40, 90, W - 90, 1010), ColorsOf(words[2]).Main, 4, new Random(1));
        DrawPaper(c, new SKRect(80, 120, W - 60, 1000), ColorsOf(words[1]).Main, -3, new Random(2));
        DrawPaper(c, new SKRect(62, 110, W - 62, 960), ColorsOf(words[3]).Main, 1, new Random(3));
        using var paint = new SKPaint { IsAntialias = true, Color = Ink };
        using var title = new SKFont(_poster, 250);
        DrawFitted(c, $"Οι {words.Count} λέξεις", 400, title, paint);
        title.Size = 250;
        DrawFitted(c, "της εβδομάδας", 620, title, paint);
        using var small = new SKFont(_sans, 44) { Embolden = true };
        var greek = System.Globalization.CultureInfo.GetCultureInfo("el-GR");
        DrawCentered(c, $"{lastDay.AddDays(-6).ToString("d MMMM", greek)} – {lastDay.ToString("d MMMM", greek)}", 780, small, paint);

        DrawPaper(c, new SKRect(150, 930, W - 110, 1190), SKColor.Parse("#1B1B1B"), -2.5f, new Random(4));
        c.Save();
        c.RotateDegrees(-2.5f, W / 2f, 1060);
        paint.Color = PaperEdge;
        using var question = new SKFont(_poster, 130);
        DrawCentered(c, "Πόσες ξέρεις;", 1108, question, paint);
        c.Restore();
    }

    void DrawWeekEnd(SKCanvas c, List<Entry> words)
    {
        DrawPaper(c, PostSheet.Paper, ColorsOf(words[4]).Main, 1.2f, new Random(5));
        using var paint = new SKPaint { IsAntialias = true, Color = Ink };
        using var title = new SKFont(_poster, 170);
        DrawCentered(c, "Ποια δεν", 260, title, paint);
        DrawCentered(c, "ήξερες;", 440, title, paint);
        using var list = new SKFont(_serif, 56);
        for (var i = 0; i < words.Count; i++) DrawCentered(c, words[i].Word, 570 + i * 74, list, paint);
        using var small = new SKFont(_sans, 42) { Embolden = true };
        DrawCentered(c, "Γράψε τη στα σχόλια", 1140, small, paint);
    }

    static void DrawFitted(SKCanvas c, string text, float baseline, SKFont font, SKPaint paint)
    {
        while (font.MeasureText(text) > W - 220) font.Size -= 4;
        DrawCentered(c, text, baseline, font, paint);
    }

    static List<List<string>> Paginate(string definition, SKFont font, Sheet sheet)
    {
        var paragraphs = SplitSenses(definition);
        font.Size = MinTextSize;
        var pages = Split();
        for (var size = MaxTextSize; size > MinTextSize; size -= 2)
        {
            font.Size = size;
            var larger = Split();
            if (larger.Count == pages.Count) return larger;
        }
        font.Size = MinTextSize;
        return pages;

        List<List<string>> Split()
        {
            const int minLines = 3;
            var perPage = (int)((sheet.Bottom - sheet.Top) / (font.Size * LineSpacing));
            var rest = Layout(paragraphs, font, W - 2 * TextMargin);
            var result = new List<List<string>>();
            while (rest.Count > perPage)
            {
                var take = Math.Min(perPage, rest.Count - minLines);
                var gap = rest.FindLastIndex(take, l => l.Length == 0);
                if (gap >= perPage * 0.6) take = gap;
                result.Add(rest.Take(take).ToList());
                rest = rest.Skip(take).SkipWhile(l => l.Length == 0).ToList();
            }
            result.Add(rest);
            return result;
        }
    }

    const int Fps = 30;
    const double QuestionSeconds = 2.5;

    public int VideoPages(Entry word)
    {
        using var font = new SKFont(_serif);
        return Paginate(word.Definition, font, VideoSheet).Count;
    }

    public void RenderVideo(Entry word, string path, string encoder)
    {
        using var font = new SKFont(_serif);
        var pages = Paginate(word.Definition, font, VideoSheet);
        var durations = pages.Select(p => Math.Max(3 + p.Sum(l => l.Length) / 15.0, 7)).Prepend(QuestionSeconds).ToList();
        pages.Insert(0, []);
        var seconds = durations.Sum();
        var frames = (int)(seconds * Fps);

        var info = new SKImageInfo(W, H, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        var c = surface.Canvas;
        var smooth = new SKSamplingOptions(SKFilterMode.Linear);
        using var wall = Picture(canvas => DrawWall(canvas, word, VideoSheet));
        var posters = pages.Select((_, i) => Picture(canvas =>
        {
            if (i == 0) DrawQuestion(canvas, word, VideoSheet);
            else DrawPoster(canvas, word, VideoSheet, i - 1, pages.Count - 1);
        })).ToList();

        var sound = Path.ChangeExtension(path, ".wav");
        Soundtrack.Write(sound, _musicDir, word.Id, seconds);

        var psi = new ProcessStartInfo(encoder, [path, $"{W}", $"{H}", $"{Fps}", sound]) { RedirectStandardInput = true, RedirectStandardError = true };
        using var process = Process.Start(psi)!;
        var error = process.StandardError.ReadToEndAsync();
        try
        {
            for (var i = 0; i < frames; i++)
            {
                DrawFrame((double)i / Fps);
                using var pixels = surface.PeekPixels();
                process.StandardInput.BaseStream.Write(pixels.GetPixelSpan());
            }
            process.StandardInput.Close();
        }
        catch (IOException) { }
        process.WaitForExit();
        File.Delete(sound);
        posters.ForEach(p => p.Dispose());
        if (process.ExitCode != 0) throw new InvalidOperationException($"Το βίντεο δεν φτιάχτηκε: {error.Result.Trim()}");

        SKImage Picture(Action<SKCanvas> draw)
        {
            using var target = SKSurface.Create(info);
            target.Canvas.Clear(SKColors.Transparent);
            draw(target.Canvas);
            return target.Snapshot();
        }

        void DrawFrame(double t)
        {
            var page = 0;
            var pageTime = t;
            while (page < pages.Count - 1 && pageTime >= durations[page]) pageTime -= durations[page++];

            c.DrawImage(wall, 0, 0, smooth);

            var slap = page == 0 ? 1 : Ease(pageTime, 0, 0.3);
            if (slap < 1) DrawPage(page - 1);
            using var fade = new SKPaint { Color = SKColors.White.WithAlpha((byte)(255 * Math.Min(1, slap * 2))) };
            c.SaveLayer(fade);
            c.Scale(1.25f - 0.25f * slap, 1.25f - 0.25f * slap, W / 2f, VideoSheet.Paper.MidY);
            c.RotateDegrees(5 * (1 - slap), W / 2f, VideoSheet.Paper.MidY);
            DrawPage(page);
            c.Restore();
        }

        void DrawPage(int page)
        {
            c.DrawImage(posters[page], 0, 0, smooth);
            DrawLines(c, pages[page], font, VideoSheet);
        }
    }

    static float Ease(double t, double start, double duration)
    {
        var x = Math.Clamp((t - start) / duration, 0, 1);
        return (float)(1 - Math.Pow(1 - x, 3));
    }

    static void DrawLines(SKCanvas c, List<string> lines, SKFont font, Sheet sheet)
    {
        using var paint = new SKPaint { IsAntialias = true, Color = Ink };
        for (var i = 0; i < lines.Count; i++)
        {
            var y = sheet.Top + i * font.Size * LineSpacing + font.Size;
            c.DrawText(lines[i], TextMargin, y, SKTextAlign.Left, font, paint);
        }
    }

    void DrawWall(SKCanvas c, Entry word, Sheet sheet)
    {
        float h = sheet.Height;
        var random = new Random(word.Id);
        c.DrawImage(Concrete(sheet.Height), 0, 0);
        DrawPaper(c, new SKRect(-40, -60, W * 0.68f, h * 0.55f), ColorsOf(word).Back, -5, random);
        DrawPaper(c, new SKRect(W * 0.45f, -40, W + 80, h * 0.6f), SKColor.Parse("#EDE6D6"), 4, random);
        DrawPaper(c, new SKRect(-60, h * 0.62f, W * 0.86f, h + 80), SKColor.Parse("#2A2A2A"), 3, random);

        using var font = new SKFont(_sans, 38) { Embolden = true };
        using var paint = new SKPaint { Color = PaperEdge, IsAntialias = true };
        DrawCentered(c, "@smarter_bywords", sheet.HandleY, font, paint);
    }

    void DrawQuestion(SKCanvas c, Entry word, Sheet sheet)
    {
        DrawPaper(c, sheet.Paper, ColorsOf(word).Main, 1.4f, new Random(word.Id * 31 + 99));
        using var paint = new SKPaint { IsAntialias = true, Color = Ink };
        using var wordFont = new SKFont(_poster, sheet.WordSize);
        while (wordFont.MeasureText(word.Word) > W - 230 && wordFont.Size > 60) wordFont.Size -= 4;
        DrawCentered(c, word.Word, sheet.WordY, wordFont, paint);
        using var questionFont = new SKFont(_poster, 150);
        DrawCentered(c, "Ξέρεις τι", 890, questionFont, paint);
        DrawCentered(c, "σημαίνει;", 1060, questionFont, paint);
    }

    void DrawPoster(SKCanvas c, Entry word, Sheet sheet, int page, int pages, string? label = null)
    {
        var random = new Random(word.Id * 31 + page);
        DrawPaper(c, sheet.Paper, ColorsOf(word).Main, page % 2 == 0 ? -1.5f : 1.2f, random);

        using var paint = new SKPaint { IsAntialias = true, Color = SKColors.Black.WithAlpha(38) };
        var dots = new SKRect(110, sheet.LabelY - 50, W - 110, sheet.WordY + 50);
        for (var row = 0; dots.Top + row * 20 < dots.Bottom; row++)
            for (var x = dots.Left + row % 2 * 10; x < dots.Right; x += 20)
                c.DrawCircle(x, dots.Top + row * 20, 9 * (1 - row * 20 / dots.Height), paint);

        paint.Color = Ink;
        using var labelFont = new SKFont(_sans, 34) { Embolden = true };
        DrawCentered(c, label ?? "Η  Λ Ε Ξ Η  Τ Η Σ  Η Μ Ε Ρ Α Σ" + (pages > 1 ? $"   {page + 1}/{pages}" : ""), sheet.LabelY, labelFont, paint);

        using var wordFont = new SKFont(_poster, sheet.WordSize);
        while (wordFont.MeasureText(word.Word) > W - 230 && wordFont.Size > 60) wordFont.Size -= 4;
        DrawCentered(c, word.Word, sheet.WordY, wordFont, paint);
    }

    static (SKColor Main, SKColor Back) ColorsOf(Entry word) => Palette[word.Id % Palette.Length];

    static void DrawPaper(SKCanvas c, SKRect rect, SKColor color, float degrees, Random random)
    {
        c.Save();
        c.RotateDegrees(degrees, rect.MidX, rect.MidY);
        using var outline = TornOutline(rect, random);
        using var paint = new SKPaint { IsAntialias = true, Color = SKColors.Black.WithAlpha(150), MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 12) };
        c.Translate(5, 9);
        c.DrawPath(outline, paint);
        c.Translate(-5, -9);
        paint.MaskFilter = null;

        paint.Color = PaperEdge;
        paint.Style = SKPaintStyle.StrokeAndFill;
        paint.StrokeWidth = 9;
        c.DrawPath(outline, paint);
        paint.Style = SKPaintStyle.Fill;
        paint.Color = color;
        c.DrawPath(outline, paint);

        c.ClipPath(outline);
        using var texture = new SKPaint { BlendMode = SKBlendMode.SoftLight };
        c.DrawImage(PaperTexture.Value, rect.Left - random.Next(400), rect.Top - random.Next(400), texture);

        paint.Style = SKPaintStyle.Stroke;
        for (var i = 0; i < 9; i++)
        {
            float x = rect.Left + random.NextSingle() * rect.Width, y = rect.Top + random.NextSingle() * rect.Height;
            paint.StrokeWidth = 1.5f + random.NextSingle() * 2;
            paint.Color = (i % 2 == 0 ? SKColors.White : SKColors.Black).WithAlpha(34);
            using var crease = new SKPath();
            crease.MoveTo(x, y);
            crease.QuadTo(x + 60, y + Around(random, 60), x + Around(random, 165) + 66, y + Around(random, 130));
            c.DrawPath(crease, paint);
        }
        c.Restore();
    }

    static readonly Lazy<SKImage> PaperTexture = new(() =>
    {
        using var surface = SKSurface.Create(new SKImageInfo(W + 600, H + 600));
        using var noise = SKShader.CreatePerlinNoiseFractalNoise(0.012f, 0.02f, 4, 7);
        using var grey = SKColorFilter.CreateColorMatrix([.33f, .33f, .33f, 0, 0, .33f, .33f, .33f, 0, 0, .33f, .33f, .33f, 0, 0, 0, 0, 0, .6f, 0]);
        using var paint = new SKPaint { Shader = noise, ColorFilter = grey };
        surface.Canvas.DrawPaint(paint);
        return surface.Snapshot();
    });

    static SKPath TornOutline(SKRect r, Random random)
    {
        var path = new SKPath();
        SKPoint[] corners = [new(r.Left, r.Top), new(r.Right, r.Top), new(r.Right, r.Bottom), new(r.Left, r.Bottom)];
        path.MoveTo(corners[0]);
        for (var side = 0; side < 4; side++)
        {
            var (from, to) = (corners[side], corners[(side + 1) % 4]);
            const int steps = 46;
            for (var i = 0; i < steps; i++)
            {
                var point = new SKPoint(from.X + (to.X - from.X) * i / steps, from.Y + (to.Y - from.Y) * i / steps);
                var tear = Around(random, 6.5f);
                path.LineTo(side % 2 == 0 ? new(point.X, point.Y + tear) : new(point.X + tear, point.Y));
            }
        }
        path.Close();
        return path;
    }

    static float Around(Random random, float range) => (random.NextSingle() * 2 - 1) * range;

    SKImage Concrete(int height) => _concrete.GetOrAdd(height, h => new Lazy<SKImage>(() => PaintConcrete(h))).Value;

    static SKImage PaintConcrete(int height)
    {
        var pixels = new SKColor[W * height];
        Parallel.For(0, height, y =>
        {
            for (var x = 0; x < W; x++)
            {
                var stains = Noise(x / 170.0, y / 170.0);
                var pits = Noise(x / 38.0 + 3, y / 38.0);
                var crack = Math.Pow(1 - Math.Abs(2 * Noise(x / 330.0 + 5, y / 330.0) - 1), 60) * 0.45;
                var light = 1 + 0.42 * (stains - 0.5) + 0.16 * (pits - 0.5) + 0.09 * (Hash(x, y) - 0.5) - crack;
                var value = (byte)Math.Clamp(92 * light, 0, 255);
                pixels[y * W + x] = new SKColor(value, value, (byte)(value * 0.97));
            }
        });
        using var bitmap = new SKBitmap(W, height) { Pixels = pixels };
        return SKImage.FromBitmap(bitmap);
    }

    static double Noise(double x, double y)
    {
        double sum = 0, weight = 0.5;
        for (var octave = 0; octave < 5; octave++, x *= 2.03, y *= 2.03, weight *= 0.5)
        {
            int left = (int)Math.Floor(x), top = (int)Math.Floor(y);
            double u = x - left, v = y - top;
            u = u * u * (3 - 2 * u);
            v = v * v * (3 - 2 * v);
            sum += weight * ((Hash(left, top) * (1 - u) + Hash(left + 1, top) * u) * (1 - v)
                + (Hash(left, top + 1) * (1 - u) + Hash(left + 1, top + 1) * u) * v);
        }
        return sum;
    }

    static double Hash(int x, int y)
    {
        unchecked
        {
            var n = (uint)(x * 374761393 + y * 668265263);
            n = (n ^ (n >> 13)) * 1274126177;
            return (n ^ (n >> 16)) / (double)uint.MaxValue;
        }
    }

    static void DrawCentered(SKCanvas c, string text, float baseline, SKFont font, SKPaint paint) =>
        c.DrawText(text, W / 2f, baseline, SKTextAlign.Center, font, paint);

    static List<string> SplitSenses(string definition) =>
        Regex.Split(definition, @"\s+(?=\[\d+\])")
             .Select(p => Regex.Replace(p.Trim(), @"\s+", " "))
             .Where(p => p.Length > 0)
             .ToList();

    static List<string> Layout(List<string> paragraphs, SKFont font, float maxWidth)
    {
        var lines = new List<string>();
        for (var i = 0; i < paragraphs.Count; i++)
        {
            if (i > 0) lines.Add("");
            var line = "";
            foreach (var token in paragraphs[i].Split(' '))
            {
                var test = line.Length == 0 ? token : line + " " + token;
                if (font.MeasureText(test) > maxWidth && line.Length > 0)
                {
                    lines.Add(line);
                    line = token;
                }
                else line = test;
            }
            if (line.Length > 0) lines.Add(line);
        }
        return lines;
    }
}
