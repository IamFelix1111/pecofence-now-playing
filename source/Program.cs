// SPDX-License-Identifier: LGPL-3.0-or-later
// PfNowPlaying: the script of a PecoFence script fence, "正在播放".
//
// It shows what Windows' media sessions play -- every one there is, for several may play at
// once -- and controls each: play or pause, the previous, the next, and the place in the song
// (the slider). It talks to the system media transport controls (Windows.Media.Control), the
// same interface the media keys and the media box use, so whatever registers a session is
// here, PfMusic among them.
//
// What it prints are rows in PecoFence's script format, written again when something changes
// (at once when a song, a state or a session changes; while a song plays, at every fifth of a
// second of the song, so that the time goes a second at a time and the bar by even steps; else
// at most every 400 ms). A song's place is counted on from where and when its app last told it
// (`Place`): an app tells now and then (MediaPlayer's about every six seconds), and taken as told
// the time went by fits and starts (seen 2026-12-31).
// What a click on a button, or the slider let go, sends on standard input it carries out at once:
// `toggle-<n>`, `prev-<n>`, `next-<n>`, `seek-<n>:0.3700`, where `<n>` is the number this
// program gave the session's app when it first showed it (a number is short: a row holds 300
// characters, a title does not fit in every button).
//
//
//
// For tries: `PfNowPlaying.exe --list` prints every session as Windows holds it.

using System.Globalization;
using System.Text;
using Windows.ApplicationModel;
using Windows.Media.Control;

namespace PfNowPlaying;

internal static partial class Program
{
    const string SkipBack = "\uE892", PlayIcon = "\uE768", PauseIcon = "\uE769", SkipForward = "\uE893";
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    static string dataDir = "";
    static int dirty = 1;                 // 1: the rows are to be written at the next round whatever changed
    static GlobalSystemMediaTransportControlsSessionManager? manager;
    static readonly Dictionary<string, (string Title, string Artist, string Album, long At)> told = new();   // by app and place: what it last said of its song, and when (tick count)
    static readonly Dictionary<string, Anchor> anchors = new(StringComparer.Ordinal);     // by app and place: where its song is counted on from (`Place`)
    static readonly Dictionary<string, string> numbers = new(StringComparer.Ordinal);     // an app and its song's title: the number its rows carry (the loop's thread alone)
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> apps = new(StringComparer.Ordinal);   // that number: the app
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> slots = new(StringComparer.Ordinal);  // that number: the slot its anchor is under
    static StreamWriter show = null!;

    // What is shown of one session.
    internal sealed record Info(string App, string Name, string Title, string Artist, string Album, string Status, bool Playing, bool Paused,
        bool CanToggle, bool CanPrev, bool CanNext, bool CanSeek, double At, double All)
    {
        // Everything but time: a change in it is shown at once.
        public string State => Status + "|" + Title + "|" + Artist + "|" + Album + "|" + CanToggle + CanPrev + CanNext + CanSeek + "|" + Name;
    }

    static async Task<int> Main(string[] args)
    {
        dataDir = Environment.GetEnvironmentVariable("PECOFENCE_DATA") is { Length: > 0 } place ? place : AppContext.BaseDirectory;
        try { Directory.CreateDirectory(dataDir); } catch (Exception) { }
        Words.Set(Environment.GetEnvironmentVariable("PECOFENCE_LANGUAGE") ?? "");
        // UTF-8 whatever the console's code page is: PecoFence reads a fence's rows as UTF-8.
        show = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        // Windows does not always answer at once (seen: a minute in which every program's request
        // failed while a song changed): asked again until it does, and the fence says so.
        for (int asked = 0; manager is null; asked++)
        {
            try { manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync(); }
            catch (Exception e) { if (asked == 0) Log("Windows' media sessions: 0x" + e.HResult.ToString("X8", Inv)); }
            if (manager is not null) break;
            if (args.Contains("--list")) { Console.OutputEncoding = new UTF8Encoding(false); Console.WriteLine(Words.Get("failed")); return 1; }
            if (asked == 0) show.Write(Block(Plain(Words.Get("failed"), "red")));
            await Task.Delay(1000);
        }
        if (args.Contains("--list")) { await List(); return 0; }
        new Thread(ReadInput) { IsBackground = true }.Start();
        string shown = "", shownState = "", shownGrid = "";
        long written = long.MinValue;
        int unanswered = 0;              // rounds in a row in which Windows did not answer
        List<Info> lastSessions = [];
        while (true)
        {
            var (read, readAt) = await Read();
            // Not answered for some seconds: asked for the sessions' keeper again.
            if (read is null)
            {
                unanswered++;
                if (unanswered == 20) { try { manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync(); } catch (Exception) { } }
                if (unanswered == 1) Log("Windows does not answer just now");
            }
            else unanswered = 0;
            // Not answered: what was last known stays.
            if (read is not null) lastSessions = read;
            var sessions = lastSessions;
            string state = string.Join("\n", sessions.Select(s => s.State));
            // Where each song is on its grid of a fifth of a second: while a song plays, a screen is
            // written as often as the grid changes (so that the time goes a second at a time and the
            // bar by even steps, not by fits and starts).
            string grid = string.Join(",", sessions.Select(s => ((long)Math.Floor(s.At * 5)).ToString(Inv)));
            string text = Block(Render(sessions));
            long now = Environment.TickCount64;
            bool going = sessions.Any(s => s.Playing && s.All > 0);
            // At once when a song, a state or a session changed (or something was clicked), and as
            // often as the grid changes while a song plays; else at most every 400 ms.
            long since = now - written;
            bool newState = state != shownState, newGrid = grid != shownGrid;
            bool due = Interlocked.Exchange(ref dirty, 0) == 1 || newState || (going ? newGrid : since >= 400);
            bool write = text != shown && due;
            if (write)
            {
                shown = text;
                shownState = state;
                shownGrid = grid;
                written = now;
                try { show.Write(text); }
                catch (Exception) { return 1; }              // nothing reads: PecoFence is gone
            }
            // Asleep till a playing song reaches the next line of its grid (not one kept at its end:
            // an app may leave its session there), at most the 100 ms of a round.
            long left = 100;
            if (going)
            {
                long gone = now - readAt;
                foreach (var s in sessions)
                    if (s.Playing && s.All > 0 && s.At < s.All)
                        left = Math.Min(left, (long)Math.Ceiling((Math.Floor(s.At * 5) + 1 - s.At * 5) * 200) - gone + 4);
            }
            int asleep = (int)Math.Clamp(left, 10, 100);
            if (trace) Console.Error.WriteLine($"{now} read {now - readAt} ms ago at {string.Join(",", sessions.Select(s => s.At.ToString("F3", Inv)))} all {string.Join(",", sessions.Select(s => s.All.ToString("F3", Inv)))} state {(newState ? "NEW" : "same")} grid {(newGrid ? "NEW" : "same")} since written {since} wrote {write} asleep {asleep}");
            await Task.Delay(asleep);
        }
    }

    // `PECOFENCE_TRACE`: every round on standard error (for tries; PecoFence drains it).
    static readonly bool trace = Environment.GetEnvironmentVariable("PECOFENCE_TRACE") is { Length: > 0 };

    // Every session Windows holds that says something (one that is closed does not), in a fixed
    // order -- by app, then by title -- so that the rows do not change places under the pointer
    // when one of them begins to play. An app may hold more than one session; what a session
    // says of its song is asked of it at most three times a second (it is a call into that
    // app), the rest is read from Windows. Null sessions when Windows did not answer; `Now`
    // the tick the places were read at.
    static async Task<(List<Info>? Sessions, long Now)> Read()
    {
        if (manager is null) return ([], 0);
        List<GlobalSystemMediaTransportControlsSession>? sessions;
        try { sessions = manager.GetSessions()?.ToList(); }
        catch (Exception) { return (null, 0); }
        if (sessions is null) return (null, 0);
        var list = new List<Info>();
        long now = Environment.TickCount64;
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);     // how many of its sessions an app has had so far
        foreach (var session in sessions)
        {
            try
            {
                string app = session.SourceAppUserModelId ?? "";
                var info = session.GetPlaybackInfo();
                if (info is null || info.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed) continue;
                seen.TryGetValue(app, out int had);
                seen[app] = had + 1;
                string slot = app + "#" + had.ToString(Inv);
                if (!told.TryGetValue(slot, out var song) || now - song.At >= 300)
                {
                    try
                    {
                        var p = await session.TryGetMediaPropertiesAsync();
                        song = (p?.Title ?? "", p?.Artist ?? "", p?.AlbumTitle ?? "", now);
                    }
                    catch (Exception) { song.At = now; }      // it says nothing just now: what it said is shown until it does
                    told[slot] = song;
                }
                var t = session.GetTimelineProperties();
                double all = (t.EndTime - t.StartTime).TotalSeconds;
                if (double.IsNaN(all) || all <= 0) all = 0;
                bool playing = info.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                bool paused = info.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused;
                double at = Place(slot, (t.Position - t.StartTime).TotalSeconds, all, t.LastUpdatedTime.UtcDateTime, playing, now);
                var c = info.Controls;
                list.Add(new Info(app, Name(app), song.Title, song.Artist, song.Album, info.PlaybackStatus.ToString(), playing, paused,
                    c is null ? playing || paused : playing ? c.IsPauseEnabled : c.IsPlayEnabled,
                    c?.IsPreviousEnabled == true, c?.IsNextEnabled == true, c?.IsPlaybackPositionEnabled == true, at, all));
            }
            catch (Exception) { }
        }
        return (list
            .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.App, StringComparer.Ordinal)
            .ThenBy(x => x.Title, StringComparer.OrdinalIgnoreCase).ToList(), now);
    }

    // Where each session's song is counted on from: the place it had at a tick. The tick is moved
    // on when the app tells a place (any place it tells is where the song was when it told), and
    // when the song is seen stopped or gone on again.
    sealed class Anchor
    {
        public DateTime Told = DateTime.MinValue;     // when the app last told Windows a place (Windows' own note of it)
        public double At;                             // the place at `Tick`
        public long Tick;
        public bool Playing;
    }

    // The place of the song of the session in `slot` at tick `now`. An app tells Windows its place
    // now and then -- MediaPlayer's, which PfMusic plays by, about every six seconds (measured
    // 2026-12-31) -- and `told` is where the song was when it did, `updated`: so while the song
    // plays the place is counted on from there, and the time goes on second by second instead of
    // by the steps of the app's telling. Stopped, or gone on again, without a word from the app
    // (its note of the place is as it was): the place the song had got to is kept, and counted on
    // from when it went on -- an app does not always tell after a pause of its own. Never past
    // the song's end, nor before its start.
    static double Place(string slot, double told, double all, DateTime updated, bool playing, long now)
    {
        lock (AnchorGate)
        {
            anchors.TryGetValue(slot, out Anchor? a);
            if (a is null || a.Told != updated)
            {
                // Counted from when the app told -- not from further than a day: such a time is no time.
                double age = (DateTime.UtcNow - updated).TotalMilliseconds;
                if (double.IsNaN(age) || age < 0 || age > 86_400_000) age = 0;
                a = new Anchor { Told = updated, At = Within(told, all), Tick = now - (long)age, Playing = playing };
                anchors[slot] = a;
            }
            else if (a.Playing != playing)
            {
                if (a.Playing) a.At = Within(a.At + (now - a.Tick) / 1000.0, all);     // was going on: where it got to
                a.Tick = now;
                a.Playing = playing;
            }
            return Within(a.At + (playing ? (now - a.Tick) / 1000.0 : 0), all);
        }
    }

    static readonly object AnchorGate = new();     // `anchors`: the loop's thread reads, a click's thread nudges

    static double Within(double at, double all)
    {
        if (double.IsNaN(at) || at < 0) return 0;
        return all > 0 && at > all ? all : at;
    }

    // The fence itself moved the song (a seek it asked for): where it asked to go is where the bar
    // is put at once -- an app tells Windows its place only now and then, and a bar that waited for
    // the telling would lag (seen 2026-12-31). The app's next telling takes over.
    static void Nudge(string slot, double at, double all, long now)
    {
        lock (AnchorGate)
        {
            anchors.TryGetValue(slot, out Anchor? a);
            anchors[slot] = new Anchor { Told = a?.Told ?? DateTime.MinValue, At = Within(at, all), Tick = now, Playing = a?.Playing ?? false };
        }
    }

    // For tries: every session as Windows holds it.
    static async Task List()
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        if (manager is null) return;
        Console.WriteLine("current: " + (manager.GetCurrentSession()?.SourceAppUserModelId ?? "<none>"));
        foreach (var s in manager.GetSessions())
        {
            try
            {
                var p = await s.TryGetMediaPropertiesAsync();
                var t = s.GetTimelineProperties();
                Console.WriteLine("  app=" + s.SourceAppUserModelId + " | " + s.GetPlaybackInfo()?.PlaybackStatus + " | title='" + p?.Title + "' artist='" + p?.Artist
                    + "' | pos=" + t.Position.TotalSeconds.ToString("F1", Inv) + " end=" + t.EndTime.TotalSeconds.ToString("F1", Inv)
                    + " | updated " + (DateTime.UtcNow - t.LastUpdatedTime.UtcDateTime).TotalSeconds.ToString("F0", Inv) + " s ago");
            }
            catch (Exception e) { Console.WriteLine("  app=" + s.SourceAppUserModelId + " | read error 0x" + e.HResult.ToString("X8", Inv)); }
        }
    }

    // What an app is called on the fence: a player of PfMusic by its fence's own title (kept in
    // the fence's data folder as title.txt; else PfMusic), a program whose name ends in .exe by
    // that name, else what Windows calls the app.
    static readonly Dictionary<string, string> names = new(StringComparer.Ordinal);
    static string Name(string app)
    {
        if (names.TryGetValue(app, out string? known)) return known;
        string name = app;
        // The player on its own (PfMusic.Player.exe) belongs to no fence: it is named so.
        if (app.Equals("PfMusic.Player.exe", StringComparison.OrdinalIgnoreCase)) name = Words.Get("alone");
        else if (app.StartsWith("PfMusic-", StringComparison.Ordinal) && app.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            name = "PfMusic";
            try
            {
                string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PecoFence", "scripts-data");
                foreach (var dir in Directory.EnumerateDirectories(root, app["PfMusic-".Length..^4] + "*"))
                {
                    string title = File.ReadAllText(Path.Combine(dir, "title.txt"), Encoding.UTF8).Trim();
                    if (title.Length > 0) { name = title; break; }
                }
            }
            catch (Exception) { }
        }
        else
        {
            if (app.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = app[..^4];
            else
            {
                try
                {
                    string? told = AppInfo.GetFromAppUserModelId(app)?.DisplayInfo?.DisplayName;
                    if (!string.IsNullOrWhiteSpace(told)) name = told;
                }
                catch (Exception) { }
            }
        }
        names[app] = name;
        return name;
    }

    // The number a session's rows carry: one for its app and song's title for as long as it is shown.
    static string Number(Info info)
    {
        string slot = info.App + "\n" + info.Title;
        if (!numbers.TryGetValue(slot, out string? number))
        {
            number = (numbers.Count + 1).ToString(Inv);
            numbers[slot] = number;
            apps[number] = info.App;
            slots[number] = slot;
        }
        return number;
    }

    static string Render(List<Info> sessions)
    {
        var text = new StringBuilder();
        foreach (var s in sessions)
        {
            string number = Number(s);
            string state = s.Playing ? Words.Get("playing") : s.Paused ? Words.Get("paused") : "";
            string source = s.Name + (state.Length > 0 ? " · " + state : "");
            string tip = string.Join(" — ", new[] { s.Title, s.Artist, s.Album }.Where(part => part.Length > 0));
            // Four rows: the song's name alone (a session that says nothing of its song: the program's
            // name in its place); under it the state and, at the right, the time; the bar with a row of
            // its own (a song without a length: an empty row, so that a session keeps its height); the
            // buttons under it (the user asked so later that day). The program that plays is not written
            // (the user asked so that day): it is in the tooltip of the state's row.
            string title = s.Title.Length > 0 ? s.Title : s.Name;
            text.AppendLine(Cells(Cell(title, ("fill", "true"), ("bold", "true"), ("tooltip", tip.Length > 0 ? tip : s.Name))));
            string told = string.Join(" — ", new[] { source, s.Artist, s.Album }.Where(part => part.Length > 0));
            text.AppendLine(Cells(Cell(state, ("fill", "true"), ("tooltip", told)),
                Cell(Clock(s.At) + " / " + Clock(s.All), ("width", "84"), ("align", "right"))));
            // Four decimals: a bar of 280 px is 0.03 px a digit, so the dot goes on smoothly.
            (string, string)[] track = s.All <= 0 ? [("fill", "true"), ("tooltip", Words.Get("cannotSeek"))]
                : s.CanSeek
                    ? [("action", "seek-" + number), ("tooltip", Words.Get("seek")), ("slider", (s.At / s.All).ToString("F4", Inv))]
                    : [("slider", (s.At / s.All).ToString("F4", Inv))];
            text.AppendLine(Cells(Cell("", track)));
            text.AppendLine(Cells(
                s.CanPrev ? Cell(SkipBack, ("action", "prev-" + number), ("tooltip", Words.Get("prev"))) : Cell(SkipBack, ("color", "gray")),
                s.CanToggle ? Cell(s.Playing ? PauseIcon : PlayIcon, ("action", "toggle-" + number), ("tooltip", Words.Get("toggle"))) : Cell(PlayIcon, ("color", "gray")),
                s.CanNext ? Cell(SkipForward, ("action", "next-" + number), ("tooltip", Words.Get("next"))) : Cell(SkipForward, ("color", "gray")),
                Cell("", ("fill", "true"))));
        }
        if (sessions.Count == 0) text.AppendLine(Plain(Words.Get("none"), "gray"));
        return text.ToString();
    }

    // A screen: `~~~` (PecoFence shows what comes after the last one), the rows, then the hidden
    // row that ends the part which stays in place.
    static string Block(string rows) => "~~~\n" + rows.TrimEnd('\n') + "\n| hidden=true pane=1\n";

    static string Clock(double seconds)
    {
        if (double.IsNaN(seconds) || seconds < 0) seconds = 0;
        var t = TimeSpan.FromSeconds(seconds);
        return t.TotalHours >= 1 ? ((int)t.TotalHours).ToString(Inv) + ":" + t.ToString(@"mm\:ss", Inv) : t.ToString(@"m\:ss", Inv);
    }

    // A cell of a row of cells: its text, then, after one `|`, its `key="value"` pairs.
    static string Cell(string text, params (string Key, string Value)[] pairs)
    {
        var cell = new StringBuilder(Clean(text));
        if (pairs.Length == 0) return cell.ToString();
        cell.Append(" | ");
        for (int i = 0; i < pairs.Length; i++)
        {
            if (i > 0) cell.Append(' ');
            cell.Append(pairs[i].Key).Append("=\"").Append(pairs[i].Value.Replace("\"", "''").Replace('\n', ' ')).Append('"');
        }
        return cell.ToString();
    }

    // A row of cells (`:: a :: b | key="value"`).
    static string Cells(params string[] cells) => ":: " + string.Join(" :: ", cells);

    // A row of text, with `color=` unless `color` is null.
    static string Plain(string text, string? color)
    {
        text = Clean(text);
        if (text.StartsWith("::", StringComparison.Ordinal) || text.StartsWith("[ ]", StringComparison.Ordinal)
            || text.StartsWith("[x]", StringComparison.OrdinalIgnoreCase) || text == "---")
            text = "\u200B" + text;            // text a fence would read as something else
        return text + (color is null ? "" : " | color=\"" + color + "\"");
    }

    // Text that comes from other programs: a fence reads `|` as the start of parameters, a line
    // break as another row, and `"` closes a quoted value.
    static string Clean(string text)
    {
        var clean = new StringBuilder(text.Length);
        foreach (char c in text.Trim())
            clean.Append(c == '|' ? '¦' : c == '"' || c == '\'' ? '\u2019' : char.IsControl(c) ? ' ' : c);
        return clean.ToString();
    }

    // What the fence's buttons and slider send, one line each; the end of the input is the end
    // of the fence.
    static void ReadInput()
    {
        var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        string? line;
        while ((line = input.ReadLine()) is not null)
        {
            line = line.Trim();
            if (line.Length == 0) continue;
            try { Act(line).GetAwaiter().GetResult(); }
            catch (Exception e) { Log("action " + line + " failed: " + e.Message); }
        }
        Environment.Exit(0);
    }

    // The session a row is of: the app's session that Windows has as current, else one that
    // plays, else one that is paused, else the first (an app may hold more than one, and a
    // player of PfMusic's keeps the last one a while after a change of song).
    static async Task<GlobalSystemMediaTransportControlsSession?> Find(string number)
    {
        if (manager is null || !apps.TryGetValue(number, out string? app)) return null;
        var mine = manager.GetSessions().Where(s => s.SourceAppUserModelId == app).ToList();
        bool Live(GlobalSystemMediaTransportControlsSession s) => s.GetPlaybackInfo() is { PlaybackStatus: not GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed };
        mine = mine.Where(Live).ToList();
        if (mine.Count == 0) return null;
        var current = manager.GetCurrentSession();
        if (current is not null && current.SourceAppUserModelId == app)
        {
            mine.RemoveAll(s => ReferenceEquals(s, current));
            mine.Insert(0, current);
        }
        bool Is(GlobalSystemMediaTransportControlsSession s, GlobalSystemMediaTransportControlsSessionPlaybackStatus wanted)
        {
            try { return s.GetPlaybackInfo()?.PlaybackStatus == wanted; } catch { return false; }
        }
        return mine.FirstOrDefault(s => Is(s, GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing))
            ?? mine.FirstOrDefault(s => Is(s, GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused))
            ?? mine[0];
    }

    static async Task Act(string line)
    {
        int dash = line.IndexOf('-');
        if (dash < 1) return;
        string verb = line[..dash], rest = line[(dash + 1)..];
        double? fraction = null;
        if (verb == "seek")
        {
            int colon = rest.LastIndexOf(':');
            if (colon < 1 || !double.TryParse(rest[(colon + 1)..], NumberStyles.Float, Inv, out var asked)) return;
            fraction = asked;
            rest = rest[..colon];
        }
        var session = await Find(rest);
        if (session is null) return;
        bool did;
        switch (verb)
        {
            case "toggle":
            {
                // Play or pause by what it does now, as the media keys do (a toggle is not every player's).
                bool playing = false;
                try { playing = session.GetPlaybackInfo()?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing; } catch { }
                did = playing ? await session.TryPauseAsync() : await session.TryPlayAsync();
                break;
            }
            case "prev": did = await session.TrySkipPreviousAsync(); break;
            case "next": did = await session.TrySkipNextAsync(); break;
            case "seek":
            {
                var t = session.GetTimelineProperties();
                double from = t.StartTime.TotalSeconds, all = (t.EndTime - t.StartTime).TotalSeconds;
                if (double.IsNaN(all) || all <= 0) return;
                did = await session.TryChangePlaybackPositionAsync((long)((from + fraction!.Value * all) * 10_000_000));
                if (did && slots.TryGetValue(rest, out string? slot)) Nudge(slot, from + fraction.Value * all, all, Environment.TickCount64);
                break;
            }
            default: return;
        }
        if (!did) Log("Windows did not take '" + line + "'");
    }

    static readonly object Gate = new();     // NowPlaying.log is written by one thread at a time

    // NowPlaying.log, in the fence's data folder: what went wrong.
    static void Log(string line)
    {
        try
        {
            lock (Gate)
            {
                string path = Path.Combine(dataDir, "NowPlaying.log");
                if (File.Exists(path) && new FileInfo(path).Length > 128 * 1024) File.Delete(path);
                File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff ", Inv) + line + Environment.NewLine, new UTF8Encoding(false));
            }
        }
        catch (Exception) { }
    }
}

// What the fence says, in PecoFence's display language.
static class Words
{
    // English, 简体中文, 繁體中文.
    static readonly Dictionary<string, string[]> Table = new()
    {
        ["playing"] = ["Playing", "播放中", "播放中"],
        ["paused"] = ["Paused", "已暂停", "已暫停"],
        ["none"] = ["Nothing is playing", "没有在播放的东西", "沒有在播放的東西"],
        ["toggle"] = ["Play or pause", "播放 / 暂停", "播放 / 暫停"],
        ["prev"] = ["Previous", "上一首", "上一首"],
        ["next"] = ["Next", "下一首", "下一首"],
        ["seek"] = ["Click or drag to move within the song", "点击或拖动以调整进度", "點擊或拖曳以調整進度"],
        ["cannotSeek"] = ["This one cannot be moved within", "这一个不能调整进度", "這一個不能調整進度"],
        ["alone"] = ["Music player (on its own)", "音乐播放器（单独版）", "音樂播放器（單獨版）"],
        ["failed"] = ["Windows' media sessions cannot be read", "读不到 Windows 的媒体会话", "讀不到 Windows 的媒體工作階段"],
    };
    static int index;

    public static void Set(string? language)
    {
        index = 0;
        if (language is null || !language.StartsWith("zh", StringComparison.OrdinalIgnoreCase)) return;
        index = language.Contains("TW", StringComparison.OrdinalIgnoreCase)
            || language.Contains("HK", StringComparison.OrdinalIgnoreCase)
            || language.Contains("Hant", StringComparison.OrdinalIgnoreCase) ? 2 : 1;
    }

    public static string Get(string key) => Table[key][index];
}
