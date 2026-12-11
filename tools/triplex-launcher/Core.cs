using System.IO;
using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Triplex;

public sealed record Hardware(string Gpu, double VramGb, bool Amd, bool Nvidia, string Cpu, double RamGb)
{
    public string Short => $"{Gpu.Replace("AMD ", "").Replace("Radeon ", "").Replace("NVIDIA ", "").Replace("GeForce ", "")} · {VramGb:0} Go · {Cpu} · {RamGb:0} Go";
}

/// What the launcher sets: the console larp shows the game, its stream budget, and the picture.
public sealed record Preset(string Name, bool SeriesS, int Budget, string Resolution, string Mode, string Sharpening, string Upscaler = "fsr", int Fps = 60)
{
    public string Summary => $"{(SeriesS ? "Series S" : "Series X")} · {Resolution.Replace("x", "×")} · {(Upscaler == "off" ? "sans upscaler" : $"{UpscalerName} {ModeFr}")} · {Fps} i/s · {(Budget > 0 ? $"{Budget} Mo" : "mémoire auto")}";
    public string UpscalerName => Upscaler == "dlss" ? "DLSS" : "FSR";
    string ModeFr => Mode switch { "native" => "Natif", "ultra quality" => "Ultra qualité", "quality" => "Qualité", "balanced" => "Équilibré", "performance" => "Performance", "ultra performance" => "Ultra perf.", _ => Mode };
}

/// A fork release: the larp zip for this PC's card, and the launcher published with it (null: none).
public sealed record Release(string Tag, string Name, string Notes, string Url, string? Sha256, string? LauncherUrl = null, string? LauncherSha256 = null);

public sealed record Session(double AvgFps, bool Crashed, bool ReachedWorld, string Why = "");

public static class Core
{
    public const string Repo = "Triplex78654/larp";
    public const string GameExe = "game_scarlett_master.exe";
    public const string TitleId = "7952987A";

    public static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TriplexEdition", "CNF");
    public static string LarpDir => Path.Combine(Root, "Larp");
    public static string LogsDir => Path.Combine(LarpDir, "logs");
    static string StateFile => Path.Combine(Root, "launcher.ini");

    // ---------- state (key = value) ----------
    public static Dictionary<string, string> LoadState()
    {
        var d = new Dictionary<string, string>();
        if (File.Exists(StateFile))
            foreach (var l in File.ReadAllLines(StateFile))
            {
                var kv = l.Split('=', 2);
                if (kv.Length == 2) d[kv[0].Trim()] = kv[1].Trim();
            }
        return d;
    }

    public static void SaveState(Dictionary<string, string> d)
    {
        Directory.CreateDirectory(Root);
        File.WriteAllLines(StateFile, d.Select(kv => $"{kv.Key} = {kv.Value}"));
    }

    // ---------- hardware ----------
    [StructLayout(LayoutKind.Sequential)]
    struct MemStatus { public uint Len, Load; public ulong Total, Avail, TotalPage, AvailPage, TotalVirt, AvailVirt, AvailExt; }
    [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref MemStatus m);

    public static Hardware DetectHardware()
    {
        string gpu = "Carte inconnue"; ulong vram = 0;
        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            foreach (var sub in root?.GetSubKeyNames() ?? [])
            {
                if (!Regex.IsMatch(sub, @"^\d{4}$")) continue;
                using var a = root!.OpenSubKey(sub);
                var desc = a?.GetValue("DriverDesc")?.ToString()?.Trim();
                if (a == null || string.IsNullOrEmpty(desc) || desc.Contains("Microsoft") || desc.Contains("Parsec") || desc.Contains("Virtual")) continue;
                ulong v = a.GetValue("HardwareInformation.qwMemorySize") switch
                {
                    long l => (ulong)l, byte[] b when b.Length >= 8 => BitConverter.ToUInt64(b), _ => 0,
                };
                if (v >= vram) { vram = v; gpu = desc; }
            }
        }
        catch { }
        string cpu = (Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0")?.GetValue("ProcessorNameString")?.ToString() ?? "Processeur").Trim();
        cpu = Regex.Replace(cpu, @"\s+\d+-Core Processor|\(R\)|\(TM\)|\s+Processor", "").Replace("AMD ", "").Trim();
        var m = new MemStatus { Len = (uint)Marshal.SizeOf<MemStatus>() };
        GlobalMemoryStatusEx(ref m);
        bool amd = Regex.IsMatch(gpu, "AMD|Radeon", RegexOptions.IgnoreCase);
        bool nv = Regex.IsMatch(gpu, "NVIDIA|GeForce|RTX|GTX", RegexOptions.IgnoreCase);
        return new Hardware(gpu, Math.Round(vram / 1073741824.0), amd, nv, cpu, Math.Round(m.Total / 1073741824.0));
    }

    /// The settings measured to hold. AMD: Series S with a 2500 MB budget whatever the card, the
    /// pair that stops the RDNA2 device removal (larp #111, #353, #704).
    /// Whether the drive holding `dir` is a spinning disk (null: unknown). Storage cmdlets, so no package is needed.
    public static bool? OnHdd(string dir)
    {
        try
        {
            var letter = Path.GetPathRoot(Path.GetFullPath(dir))![0];
            var psi = new ProcessStartInfo("powershell.exe", $"-NoProfile -Command \"(Get-Partition -DriveLetter {letter} | Get-Disk | Get-PhysicalDisk).MediaType\"") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
            using var p = Process.Start(psi)!;
            var type = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit(15000);
            return type == "HDD" ? true : type == "SSD" ? false : null;
        }
        catch (Exception) { return null; }
    }

    // The resolution may be above the screen's: the game draws at it and scales down, a sharper picture.
    public static Preset Pick(Hardware hw, string look = "stable", string console = "auto")
    {
        // v1.2.1+ holds as a Series X on RDNA2 (95 min on an RX 6950 XT 16 GB); 12 GB holds too but runs out of memory driving
        // up to 12 GB: Series S with a 2500 MB budget. Driving as a Series X with the game's own budget
        // went past the card's memory on an RX 6750 XT 12 GB (10.8 of 10.6 GB, 13 hitches a session).
        bool light = hw.VramGb <= 12;
        bool s = console switch { "s" => true, "x" => false, _ => light };
        // 12 GB as a Series S: the game's own budget (2026-12-08, RX 6750 XT: 2500 refused textures; default 0 refusals, 45 min, 8.4 of 10.6 GB).
        int budget = light && hw.VramGb < 12 ? 2500 : 0; // 0: the game's own
        var up = UpscalerFor(hw);
        if (hw.VramGb > 0 && hw.VramGb < 10) return new("fluide", s, 2000, "1920x1080", "quality", "0.5", up);
        return look switch
        {
            "belle" => new("belle", s, budget, "3840x2160", "performance", "0.7", up),
            "fluide" => new("fluide", s, budget, "1920x1080", "quality", "0.5", up),
            _ => new("stable", s, budget, "2560x1440", "balanced", "0.7", up),
        };
    }

    /// The card's own upscaler: DLSS on NVIDIA (larp's "dlss", its DLLs in bin\dlss of the NVIDIA zip), FSR elsewhere.
    /// Both take the same modes (larp-game settings.rs, upscaler and upscaler_mode).
    public static string UpscalerFor(Hardware hw) => hw.Nvidia && !hw.Amd ? "dlss" : "fsr";

    /// Whether this PC gets Triplex's own larp (the AMD zip): the menu key choice (LARP_MENU_KEY) is ours,
    /// the official NVIDIA build keeps F10.
    public static bool TriplexBuild(Hardware hw) => !(hw.Nvidia && !hw.Amd);

    public static void Apply(Preset p)
    {
        var opt = Path.Combine(LarpDir, "options.ini");
        var lines = File.Exists(opt) ? File.ReadAllLines(opt).ToList() : ["frame_rate = 60"];
        int i = lines.FindIndex(l => Regex.IsMatch(l, @"^\s*stream_budget\s*="));
        var budget = p.Budget > 0 ? p.Budget.ToString() : "default";
        if (i >= 0) lines[i] = $"stream_budget = {budget}"; else lines.Add($"stream_budget = {budget}");
        File.WriteAllLines(opt, lines);

        var ini = Path.Combine(LarpDir, "data", TitleId, "settings.ini");
        Directory.CreateDirectory(Path.GetDirectoryName(ini)!);
        // larp writes the file with every key and its comments at the first start; before that, these lines are all it needs
        File.WriteAllText(ini, PatchSettings(File.Exists(ini) ? File.ReadAllText(ini) : "[picture]\n", p));
    }

    /// settings.ini text with the preset's picture keys (and, but for "belle", light ray tracing) set.
    public static string PatchSettings(string text, Preset p)
    {
        text = text.Replace("\r\n", "\n"); // CRLF would miss the "[section]\n" inserts
        if (!text.Contains("[picture]\n")) text += "\n[picture]\n";
        var set = new (string Key, string Val)[] { ("resolution", p.Resolution), ("upscaler", p.Upscaler), ("upscaler_mode", p.Mode), ("upscaler_sharpening", p.Sharpening) };
        foreach (var (k, v) in set)
        {
            var re = new Regex($@"^{k}\s*=.*$", RegexOptions.Multiline);
            text = re.IsMatch(text) ? re.Replace(text, $"{k} = {v}", 1) : text.Replace("[picture]\n", $"[picture]\n{k} = {v}\n");
        }
        // Light ray tracing (2026-12-08, RX 6750 XT 1440p: no visible loss), except for "belle". These keys sit in [untested].
        if (p.Name != "belle")
            foreach (var (k, v) in new[] { ("rt_local_shadows", "low"), ("rt_directional_shadows", "low"), ("rt_dynamic_shadows", "off"), ("rt_lod_light_shadows", "off"), ("volumetrics_quality", "low") })
            {
                var re = new Regex($@"^{k}\s*=.*$", RegexOptions.Multiline);
                if (re.IsMatch(text)) text = re.Replace(text, $"{k} = {v}", 1);
                else text = text.Contains("[untested]\n") ? text.Replace("[untested]\n", $"[untested]\n{k} = {v}\n") : text + $"\n[untested]\n{k} = {v}\n";
            }
        return text;
    }

    // ---------- install / update from the fork's releases ----------
    static readonly HttpClient Http = new() { DefaultRequestHeaders = { { "User-Agent", "triplex-launcher" } }, Timeout = TimeSpan.FromMinutes(30) };

    public static async Task<Release?> LatestRelease(Hardware hw)
    {
        using var doc = JsonDocument.Parse(await Http.GetStringAsync($"https://api.github.com/repos/{Repo}/releases/latest"));
        var r = doc.RootElement;
        string want = hw.Nvidia && !hw.Amd ? "windows-FULL.zip" : "windows-amd-FULL.zip";
        static string? Sha(JsonElement a) => a.TryGetProperty("digest", out var d) ? d.GetString()?.Replace("sha256:", "") : null;
        var assets = r.GetProperty("assets").EnumerateArray().ToList();
        var exe = assets.FirstOrDefault(a => (a.GetProperty("name").GetString() ?? "").EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
        foreach (var a in assets)
        {
            var name = a.GetProperty("name").GetString() ?? "";
            if (!name.EndsWith(want)) continue;
            return new(r.GetProperty("tag_name").GetString()!, r.GetProperty("name").GetString() ?? "", r.GetProperty("body").GetString() ?? "", a.GetProperty("browser_download_url").GetString()!, Sha(a),
                exe.ValueKind == JsonValueKind.Object ? exe.GetProperty("browser_download_url").GetString() : null,
                exe.ValueKind == JsonValueKind.Object ? Sha(exe) : null);
        }
        return null;
    }

    /// Whether the release carries a launcher other than this one (by SHA-256; a release without
    /// a launcher, or without its digest, never asks for one).
    public static bool LauncherOutdated(Release rel)
    {
        if (rel.LauncherUrl == null || rel.LauncherSha256 == null || Environment.ProcessPath is not string self) return false;
        using var f = File.OpenRead(self);
        return !Convert.ToHexString(SHA256.HashData(f)).Equals(rel.LauncherSha256, StringComparison.OrdinalIgnoreCase);
    }

    /// Downloads `url` to `dest`, checking its SHA-256 when the release gives one.
    static async Task Download(string url, string? sha256, string dest, IProgress<double> progress)
    {
        using (var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead))
        {
            resp.EnsureSuccessStatusCode();
            long total = resp.Content.Headers.ContentLength ?? 0, done = 0;
            await using var src = await resp.Content.ReadAsStreamAsync();
            await using var dst = File.Create(dest);
            var buf = new byte[1 << 20];
            for (int n; (n = await src.ReadAsync(buf)) > 0;)
            {
                await dst.WriteAsync(buf.AsMemory(0, n));
                done += n;
                if (total > 0) progress.Report((double)done / total);
            }
        }
        if (sha256 != null)
        {
            await using var f = File.OpenRead(dest);
            var got = Convert.ToHexString(await SHA256.HashDataAsync(f));
            if (!got.Equals(sha256, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(dest);
                throw new InvalidDataException("le fichier téléchargé est abîmé (empreinte différente), réessaie");
            }
        }
    }

    /// Downloads the release's launcher beside this one, then starts a small script that waits for
    /// this launcher to close, puts the new one in its place and opens it. The caller then quits.
    public static async Task UpdateLauncher(Release rel, IProgress<double> progress)
    {
        var self = Environment.ProcessPath!;
        var fresh = self + ".new";
        await Download(rel.LauncherUrl!, rel.LauncherSha256, fresh, progress);
        var script = Path.Combine(Path.GetTempPath(), "triplex-update.cmd");
        // move retries while this process still holds the file; the old exe is kept as .old until the next update
        File.WriteAllText(script, $"""
            @echo off
            set n=0
            :again
            timeout /t 1 /nobreak >nul
            move /y "{self}" "{self}.old" >nul 2>&1 || (set /a n+=1 & if %n% lss 30 goto again)
            move /y "{fresh}" "{self}" >nul 2>&1
            start "" "{self}"
            del "%~f0"
            """);
        Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{script}\"") { UseShellExecute = false, CreateNoWindow = true });
    }

    /// Downloads the FULL zip, checks its SHA-256, and lays it over the install, keeping the
    /// player's own files (options, controls, game folder, cache, saves, logs).
    public static async Task Install(Release rel, IProgress<double> progress)
    {
        Directory.CreateDirectory(Root);
        var zip = Path.Combine(Root, "download.zip");
        await Download(rel.Url, rel.Sha256, zip, progress);
        try { InstallZip(zip, LarpDir); }
        finally { File.Delete(zip); }
    }

    /// Lays `zip` (its files under Larp/) over the install in `dir`, all or nothing. Every file is
    /// extracted beside the install first: a broken zip or a full disk leaves it as it was. Then each
    /// goes in place, the file it replaces moved aside; if one cannot be (the game or an antivirus
    /// holding it), the files already put in are taken out and the old ones put back.
    public static void InstallZip(string zip, string dir)
    {
        string[] keep = ["options.ini", "controls.ini", "game-dir.txt"];
        dir = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar);
        var stamp = DateTime.Now.Ticks;
        var stage = $"{dir}.new-{stamp}";
        var aside = $"{dir}.old-{stamp}";
        var parent = Path.GetDirectoryName(dir)!;
        Directory.CreateDirectory(parent);
        // what an update cut short left (only the staging copies: a kept .old- folder holds files a failed put-back could not restore)
        foreach (var left in Directory.GetDirectories(parent, Path.GetFileName(dir) + ".new-*")) TryDeleteDir(left);
        bool keepAside = false;
        var files = new List<string>();
        try
        {
            using (var archive = ZipFile.OpenRead(zip))
                foreach (var e in archive.Entries)
                {
                    var rel_ = e.FullName.StartsWith("Larp/") ? e.FullName[5..] : e.FullName;
                    if (rel_.Length == 0 || rel_.EndsWith('/')) continue;
                    var dest = Path.GetFullPath(Path.Combine(dir, rel_));
                    if (!dest.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue; // a zip entry may not climb out
                    if (keep.Contains(rel_) && File.Exists(dest)) continue;
                    var name = Path.GetRelativePath(dir, dest);
                    var staged = Path.Combine(stage, name);
                    Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
                    e.ExtractToFile(staged, true);
                    files.Add(name);
                }
            var movedAside = new List<string>();
            var placed = new List<string>();
            try
            {
                foreach (var name in files)
                {
                    var dest = Path.Combine(dir, name);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    if (File.Exists(dest))
                    {
                        var old = Path.Combine(aside, name);
                        Directory.CreateDirectory(Path.GetDirectoryName(old)!);
                        File.Move(dest, old);
                        movedAside.Add(name);
                    }
                    File.Move(Path.Combine(stage, name), dest);
                    placed.Add(name);
                }
            }
            catch
            {
                foreach (var name in placed) TryDelete(Path.Combine(dir, name));
                foreach (var name in movedAside)
                    try { File.Move(Path.Combine(aside, name), Path.Combine(dir, name), true); }
                    catch (Exception) { keepAside = true; } // never delete an old file that is not back in place
                throw;
            }
        }
        finally
        {
            TryDeleteDir(stage);
            if (!keepAside) TryDeleteDir(aside);
        }
    }

    static void TryDelete(string file) { try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    static void TryDeleteDir(string d) { try { if (Directory.Exists(d)) Directory.Delete(d, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    // ---------- the game's folder ----------
    public static string? GameDir()
    {
        var f = Path.Combine(LarpDir, "game-dir.txt");
        if (!File.Exists(f)) return null;
        var d = File.ReadLines(f).FirstOrDefault()?.Trim();
        return d != null && File.Exists(Path.Combine(d, GameExe)) ? d : null;
    }

    public static void SetGameDir(string dir) => File.WriteAllText(Path.Combine(LarpDir, "game-dir.txt"), dir + Environment.NewLine);

    public static string? FindGame(CancellationToken ct)
    {
        var opts = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 6, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint };
        string[] skip = [@"\Windows\", @"\Program Files\WindowsApps\", @"\$Recycle.Bin\", @"\AppData\"];
        var hits = new List<string>();
        foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady))
            foreach (var hit in Directory.EnumerateFiles(drive.RootDirectory.FullName, GameExe, opts))
            {
                ct.ThrowIfCancellationRequested();
                if (!skip.Any(s => hit.Contains(s, StringComparison.OrdinalIgnoreCase))) hits.Add(Path.GetDirectoryName(hit)!);
            }
        // a lone copy of the .exe (in Downloads, say) is not the game: the whole build has the most beside it
        return hits.MaxBy(d => Directory.EnumerateFileSystemEntries(d).Count());
    }

    // ---------- play ----------
    static readonly Regex Making = new(@"\((\d+) being made\)");
    static readonly Regex Fps = new(@" ([0-9.]+) fps,");
    static readonly Regex Draws = new(@"(\d+) draws/frame");

    /// Starts larp as bin\launch.ps1 does and reports what its log says while it runs.
    public static Process Play(Preset p, string menuKey, string prompts, bool skipIntro, bool borderless, Action<string> line, Action<int> exited)
    {
        var bin = Path.Combine(LarpDir, "bin");
        var log = LastLog;
        var args = new List<string> { Path.Combine(bin, "larp.exe"), "run", Path.Combine(GameDir()!, GameExe), "--execute" };
        if (p.SeriesS) args.AddRange(["--console", "series-s"]);
        if (p.Budget > 0) args.AddRange(["--stream-budget", p.Budget.ToString()]);
        args.AddRange(["--", "-skipToIIS"]);
        // cmd writes larp's output to the log itself: the log stays whole if the launcher is closed mid-game
        var psi = new ProcessStartInfo("cmd.exe") { WorkingDirectory = LarpDir, UseShellExecute = false, CreateNoWindow = true };
        psi.Arguments = "/d /s /c \"" + string.Join(" ", args.Select(Quote)) + " > " + Quote(log) + " 2>&1\"";
        foreach (var k in psi.Environment.Keys.Where(k => k.StartsWith("LARP_")).ToList()) psi.Environment.Remove(k);
        psi.Environment["LARP_CACHE_DIR"] = Path.Combine(LarpDir, "cache");
        psi.Environment["LARP_DATA_DIR"] = Path.Combine(LarpDir, "data");
        psi.Environment["LARP_FRAME_RATE"] = p.Fps.ToString();
        if (skipIntro) psi.Environment["LARP_SKIP_INTRO"] = "1"; // the intro movie, straight to the menu
        // a frameless window over the whole screen: AMD Fluid Motion Frames only works on one
        psi.Environment["LARP_DISPLAY_MODE"] = borderless ? "borderless" : "windowed";
        psi.Environment["LARP_DLSS_PATH"] = Path.Combine(bin, "dlss");
        psi.Environment["LARP_FSR_PATH"] = Path.Combine(bin, "fsr");
        psi.Environment["LARP_DS_TRIGGERS"] = "1";
        // the in-game menu's key when another program takes F10 (larp keeps F10 for a key it refuses)
        if (menuKey is "F11" or "F12" or "INSERT" or "HOME" or "END") psi.Environment["LARP_MENU_KEY"] = menuKey;
        psi.Environment["LARP_PROMPTS"] = prompts is "xbox" or "ps" or "keys" ? prompts : "auto";
        psi.Environment["LARP_D3D12_DRED"] = "0"; // off: +1 fps (A/B 2026-12-08); "1" only to name the cause of a lost card
        psi.Environment["LARP_KEEP_WORLD_LOAD"] = "1"; // A/B 2026-12-08: world entry's worst stall 773 -> 523 ms, +1.5 fps
        Directory.CreateDirectory(LogsDir);
        Directory.CreateDirectory(psi.Environment["LARP_CACHE_DIR"]!);
        File.WriteAllText(log, "");
        var proc = Process.Start(psi)!;
        Task.Run(async () =>
        {
            using var fs = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var rd = new StreamReader(fs);
            var part = "";
            while (true)
            {
                bool ended = proc.HasExited;
                var chunk = await rd.ReadToEndAsync();
                if (chunk.Length > 0)
                {
                    var lines = (part + chunk).Split('\n');
                    part = lines[^1];
                    foreach (var l in lines[..^1]) line(l.TrimEnd('\r'));
                }
                if (ended) { if (part.Length > 0) line(part); break; }
                await Task.Delay(1000);
            }
            exited(proc.ExitCode);
        });
        return proc;
    }

    /// cmd's own quoting: a value with a space or one of its operators goes in double quotes.
    public static string Quote(string a) => a.Length > 0 && !a.Any(c => c is ' ' or '&' or '(' or ')' or '^' or '|' or '<' or '>') ? a : "\"" + a.Replace("\"", "") + "\"";

    public static bool Running() => Process.GetProcessesByName("larp").Length > 0;

    public static string LastLog => Path.Combine(LogsDir, "play.log");

    public static IEnumerable<string> ReadLog(string f)
    {
        using var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var rd = new StreamReader(fs);
        while (rd.ReadLine() is string l) yield return l;
    }

    /// A zip in the logs folder (not the Desktop) with what Triplex needs to read a session: the last logs and the
    /// settings, with the Windows user name taken out of every path.
    public static string PackLogs()
    {
        Directory.CreateDirectory(LogsDir);
        var zip = Path.Combine(LogsDir, $"cnf-journaux-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
        var files = Directory.Exists(LogsDir) ? Directory.GetFiles(LogsDir, "play*.log").OrderByDescending(File.GetLastWriteTime).Take(5).ToList() : [];
        files.AddRange(new[] { StateFile, Path.Combine(LarpDir, "options.ini"), Path.Combine(LarpDir, "data", TitleId, "settings.ini") }.Where(File.Exists));
        WriteZip(zip, files);
        return zip;
    }

    /// Each file in the zip under its own name, the Windows user name taken out, the send link
    /// left out of launcher.ini, and only the last `maxChars` of a long file.
    static void WriteZip(string zip, IEnumerable<string> files, int maxChars = int.MaxValue)
    {
        var user = Environment.UserName;
        using var archive = ZipFile.Open(zip, ZipArchiveMode.Create);
        foreach (var f in files)
        {
            var text = string.Join("\n", ReadLog(f).Where(l => !l.TrimStart().StartsWith("crash_webhook")));
            if (text.Length > maxChars) text = "[début coupé]\n" + text[^maxChars..];
            if (user.Length > 2) text = Regex.Replace(text, Regex.Escape(user), "<utilisateur>", RegexOptions.IgnoreCase);
            using var w = new StreamWriter(archive.CreateEntry(Path.GetFileName(f)).Open());
            w.Write(text);
        }
    }

    // ---------- crash reports to Triplex (a Discord webhook he gives) ----------
    /// A Discord webhook link: https, Discord's own host, /api/webhooks/<id>/<token>.
    public static bool ValidWebhook(string url) =>
        Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) && u.Scheme == "https"
        && u.Host is "discord.com" or "discordapp.com" or "ptb.discord.com" or "canary.discord.com"
        && Regex.IsMatch(u.AbsolutePath, @"^/api/webhooks/\d+/[\w-]+/?$");

    /// Triplex's own link, built into his releases (webhook.txt, never in the sources): null in a build without it.
    public static readonly string? BuiltInWebhook = ReadBuiltInWebhook();

    static string? ReadBuiltInWebhook()
    {
        using var s = typeof(Core).Assembly.GetManifestResourceStream("webhook.txt");
        if (s == null) return null;
        var url = new StreamReader(s).ReadToEnd().Trim();
        return ValidWebhook(url) ? url : null;
    }

    /// The link reports go to: the player's own, else the one built in.
    public static string? Webhook(Dictionary<string, string> state) =>
        state.GetValueOrDefault("crash_webhook") is string own && ValidWebhook(own) ? own : BuiltInWebhook;

    /// The crash report: the last log (its last 6 million characters at most: Discord takes 10 MB),
    /// the title's crashes.log and the settings, zipped in the temp folder.
    public static string CrashZip()
    {
        var zip = Path.Combine(Path.GetTempPath(), $"cnf-plantage-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
        var files = new[] { LastLog, Path.Combine(LarpDir, "data", TitleId, "crashes.log"), StateFile,
            Path.Combine(LarpDir, "options.ini"), Path.Combine(LarpDir, "data", TitleId, "settings.ini"), Path.Combine(LarpDir, "BUILD.txt") }.Where(File.Exists);
        WriteZip(zip, files, 6_000_000);
        return zip;
    }

    /// Posts `text` and the zip to the webhook; throws with Discord's answer when it refuses.
    public static async Task SendReport(string webhook, string zip, string text)
    {
        using var form = new MultipartFormDataContent();
        // no @everyone or other mention from a report's text
        var payload = JsonSerializer.Serialize(new { content = text.Length > 1900 ? text[..1900] : text, allowed_mentions = new { parse = Array.Empty<string>() } });
        form.Add(new StringContent(payload, System.Text.Encoding.UTF8, "application/json"), "payload_json");
        var file = new ByteArrayContent(await File.ReadAllBytesAsync(zip));
        file.Headers.ContentType = new("application/zip");
        form.Add(file, "files[0]", Path.GetFileName(zip));
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        using var r = await Http.PostAsync(webhook.Trim(), form, cts.Token);
        if (!r.IsSuccessStatusCode) throw new HttpRequestException($"Discord a refusé l'envoi ({(int)r.StatusCode})");
    }

    /// The version line of BUILD.txt, or "".
    public static string Build() => File.Exists(Path.Combine(LarpDir, "BUILD.txt")) ? File.ReadLines(Path.Combine(LarpDir, "BUILD.txt")).FirstOrDefault()?.Trim() ?? "" : "";

    public static int? PipelinesLeft(string l) => Making.Match(l) is { Success: true } m ? int.Parse(m.Groups[1].Value) : null;
    /// The title has every pipeline it waited for: its screen now waits for Enter.
    public static bool TitleReady(string l) => l.Contains("render phases are built") || l.Contains("every queued one is made");
    /// Thousands of draws a frame: the city, not a menu or a loading screen.
    public static bool WorldReached(string l) => Draws.Match(l) is { Success: true } m && int.Parse(m.Groups[1].Value) >= 1000;

    // The signs of a crash in larp's log, as upstream's tools/measure/analyze.py reads them.
    static readonly string[] CrashMarkers = ["host gpu failure", "fatal exception", "unhandled exception", "panicked",
        "device removed", "dxgi_error_device_removed", "0x887a0005", "0x887a0006"];
    /// Access violation, stack buffer overrun, breakpoint, heap corruption, device removed / hung.
    static readonly HashSet<long> CrashExitCodes = [-1073741819, -1073740791, -2147483645, -1073740940, -2005270523, -2005270524];
    static readonly Regex TitleExit = new(@"title exited with(?: code)?\s+(-?\d+)");

    /// Whether an exit code (larp's own, or the title's in the log) is a crash's.
    public static bool CrashCode(long code) => CrashExitCodes.Contains(code) || CrashExitCodes.Contains(unchecked((int)(uint)code));

    public static Session Summarize(IEnumerable<string> lines, int exitCode = 0)
    {
        bool world = false, crash = false; double sum = 0; int n = 0;
        string why = CrashCode(exitCode) ? $"code de sortie {exitCode}" : "";
        foreach (var raw in lines)
        {
            var l = Regex.Replace(raw, @"\x1b\[[0-9;]*m", "");
            var low = l.ToLowerInvariant();
            if (why == "" && CrashMarkers.FirstOrDefault(low.Contains) is string marker) why = marker;
            if (why == "" && TitleExit.Match(low) is { Success: true } te && long.TryParse(te.Groups[1].Value, out var code) && CrashCode(code)) why = $"code de sortie du jeu {code}";
            if (l.Contains("host GPU failure")) crash = true;
            if (!WorldReached(l)) continue;
            world = true;
            if (Fps.Match(l) is { Success: true } m && double.TryParse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture, out var f)) { sum += f; n++; }
        }
        crash |= why != "";
        return new(n > 0 ? Math.Round(sum / n, 1) : 0, crash, world, why);
    }

    /// Run with --selftest: exit code 0 when the rules above hold.
    public static int SelfTest()
    {
        var amd16 = new Hardware("AMD Radeon RX 6950 XT", 16, true, false, "Ryzen 7 5800X3D", 32);
        var nv16 = new Hardware("NVIDIA GeForce RTX 4080", 16, false, true, "x", 32);
        var amd8 = new Hardware("AMD Radeon RX 6600", 8, true, false, "x", 16);
        bool ok = Pick(amd16) is { SeriesS: false, Budget: 0, Resolution: "2560x1440" }
            && Pick(amd16, "stable", "s").SeriesS
            && Pick(amd16 with { VramGb = 11 }) is { SeriesS: true, Budget: 2500 }
            && Pick(amd16 with { VramGb = 12 }) is { SeriesS: true, Budget: 0, Resolution: "2560x1440" }
            && Pick(nv16) is { SeriesS: false, Budget: 0 }
            && Pick(amd8) is { Resolution: "1920x1080", Budget: 2000 }
            && Pick(amd16, "belle").Resolution == "3840x2160"
            && Pick(amd16, "stable", "x").SeriesS == false
            && Quote(@"D:\Jeux\a b\x.exe") == "\"D:\\Jeux\\a b\\x.exe\"" && Quote("--execute") == "--execute"
            && PipelinesLeft("x pipelines (80535 being made) y") == 80535
            && Summarize(["\x1b[32mINFO\x1b[0m 60.0 fps, 98 draws/frame", "the title's render phases are built", "x 30.0 fps, 7000 draws/frame", "x 20.0 fps, 6000 draws/frame"]) is { AvgFps: 25, Crashed: false, ReachedWorld: true }
            && Summarize(["x 60.0 fps, 98 draws/frame", "host GPU failure: removed"]) is { Crashed: true, ReachedWorld: false }
            && TitleReady("pipelines: every queued one is made, the title gets its input")
            && Summarize(["x 30.0 fps, 7000 draws/frame", "ERROR larp: title main thread panicked at x"]) is { Crashed: true, Why: "panicked" }
            && Summarize(["x 30.0 fps, 7000 draws/frame", "INFO title exited with code -1073741819"]) is { Crashed: true }
            && Summarize(["x 30.0 fps, 7000 draws/frame", "INFO title exited with code 0"]) is { Crashed: false, Why: "" }
            && Summarize(["x 30.0 fps, 7000 draws/frame"], unchecked((int)0xC0000005)) is { Crashed: true }
            && ValidWebhook("https://discord.com/api/webhooks/123456/abc-DEF_9") && !ValidWebhook("http://discord.com/api/webhooks/1/a")
            && !ValidWebhook("https://evil.com/api/webhooks/1/a") && !ValidWebhook("https://discord.com.evil.com/api/webhooks/1/a") && !ValidWebhook("pas un lien")
            && PatchSettings("[picture]\r\nresolution = x\r\n[untested]\r\nfoo = 1\r\n", Pick(amd16)) is var ps
            && ps.Contains("upscaler_mode = ") && ps.Split("[untested]").Length == 2 && ps.Contains("rt_local_shadows = low") && !ps.Contains('\r')
            && PatchSettings("[other]\n", Pick(amd16)).Contains("[picture]\nupscaler_sharpening = ")
            && Pick(nv16).Upscaler == "dlss" && Pick(amd16).Upscaler == "fsr" && Pick(amd8).Upscaler == "fsr"
            && Pick(nv16).Summary.Contains("DLSS Équilibré") && !TriplexBuild(nv16) && TriplexBuild(amd16)
            && InstallTest();
        return ok ? 0 : 1;
    }

    /// InstallZip on a scratch folder: the files land and the player's are kept; with a file held open
    /// (as the game or an antivirus would), it throws and the install is left exactly as it was.
    static bool InstallTest()
    {
        var root = Path.Combine(Path.GetTempPath(), "triplex-selftest-" + Guid.NewGuid().ToString("N"));
        var dir = Path.Combine(root, "Larp");
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "bin"));
            File.WriteAllText(Path.Combine(dir, "options.ini"), "mine");
            File.WriteAllText(Path.Combine(dir, "bin", "a.dll"), "old a");
            File.WriteAllText(Path.Combine(dir, "bin", "b.dll"), "old b");
            var zip = Path.Combine(root, "x.zip");
            using (var z = ZipFile.Open(zip, ZipArchiveMode.Create))
                foreach (var (name, text) in new[] { ("Larp/options.ini", "theirs"), ("Larp/bin/a.dll", "new a"), ("Larp/bin/b.dll", "new b"), ("Larp/bin/c.dll", "new c"), ("Larp/../evil.txt", "x") })
                    using (var w = new StreamWriter(z.CreateEntry(name).Open())) w.Write(text);
            string Read(string f) => File.Exists(Path.Combine(dir, f)) ? File.ReadAllText(Path.Combine(dir, f)) : "";
            bool failed = false;
            using (new FileStream(Path.Combine(dir, "bin", "b.dll"), FileMode.Open, FileAccess.Read, FileShare.None))
                try { InstallZip(zip, dir); } catch (IOException) { failed = true; }
            bool rolledBack = failed && Read(@"bin\a.dll") == "old a" && Read(@"bin\b.dll") == "old b" && Read(@"bin\c.dll") == ""
                && Directory.GetDirectories(root).Length == 1; // nothing left beside the install
            InstallZip(zip, dir);
            bool installed = Read(@"bin\a.dll") == "new a" && Read(@"bin\b.dll") == "new b" && Read(@"bin\c.dll") == "new c"
                && Read("options.ini") == "mine" && !File.Exists(Path.Combine(root, "evil.txt")) && Directory.GetDirectories(root).Length == 1;
            return rolledBack && installed;
        }
        finally { TryDeleteDir(root); }
    }
}
