using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ManusReader.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ManusReader.Services;

// Kokoro-sv (https://github.com/joakimeriksson/kokoro-sv, Apache-2.0) – free, local
// Swedish voices. It is Python code, so ManusReader downloads its own private Python
// with locked packages (via uv) and pinned models to %LOCALAPPDATA%\ManusReader\kokoro.
// A Python the user may have installed is never used or changed.
//
// Loading the model takes several seconds, so one worker process
// (Kokoro/kokoro_worker.py) is kept running and is fed lines over stdin/stdout.
public static class Kokoro
{
    public const int SampleRate = 24000;
    public const double InstalledSizeGb = 2;

    // Bump when the packages, models or Python version change: forces a reinstall.
    private const string InstallVersion = "1";
    private const string PythonVersion = "3.12.10";
    private const string UvUrl =
        "https://github.com/astral-sh/uv/releases/download/0.11.32/uv-x86_64-pc-windows-msvc.zip";

    private const string VoicesRepo = "kokoro-sv-voices";
    private const string G2pRepo = "kokoro-sv-g2p";
    private static readonly Dictionary<string, string> Revisions = new()
    {
        [VoicesRepo] = "97200c43d189c2aabafc1432b97cb28db18033bf",
        [G2pRepo] = "a5aac876ccb2bf7480a129774c7e89cf3bbeac01",
    };

    public record CatalogVoice(string Id, string Display, VoiceGender Gender);

    // Klara and Viktor first: they have their own models and sound the liveliest.
    public static readonly IReadOnlyList<CatalogVoice> Catalog = new List<CatalogVoice>
    {
        new("Klara",  "Klara – Kvinna, livlig (SV)",       VoiceGender.Kvinna),
        new("Stina",  "Stina – Kvinna, uttrycksfull (SV)", VoiceGender.Kvinna),
        new("Alice",  "Alice – Kvinna, lugn (SV)",         VoiceGender.Kvinna),
        new("Ebba",   "Ebba – Kvinna (SV)",                VoiceGender.Kvinna),
        new("Elsa",   "Elsa – Kvinna (SV)",                VoiceGender.Kvinna),
        new("Greta",  "Greta – Kvinna, skånska (SV)",      VoiceGender.Kvinna),
        new("Viktor", "Viktor – Man, livlig (SV)",         VoiceGender.Man),
        new("Björn",  "Björn – Man, mörk (SV)",            VoiceGender.Man),
        new("Anton",  "Anton – Man (SV)",                  VoiceGender.Man),
        new("Lars",   "Lars – Man (SV)",                   VoiceGender.Man),
        new("Nils",   "Nils – Man (SV)",                   VoiceGender.Man),
        new("Oskar",  "Oskar – Man (SV)",                  VoiceGender.Man),
    };

    public static string RootDir { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ManusReader", "kokoro");

    private static string EnvDir => Path.Combine(RootDir, "env");
    private static string ModelsDir => Path.Combine(RootDir, "models");
    private static string PythonExe => Path.Combine(EnvDir, "Scripts", "python.exe");
    private static string MarkerPath => Path.Combine(RootDir, "installed.txt");

    // The marker is written last, after the worker has started successfully once.
    public static bool IsInstalled
    {
        get
        {
            try { return File.Exists(PythonExe) && File.ReadAllText(MarkerPath) == InstallVersion; }
            catch (IOException) { return false; }
        }
    }

    public static List<(string Name, string Display, VoiceGender Gender)> InstalledVoices() =>
        IsInstalled ? Catalog.Select(v => (v.Id, v.Display, v.Gender)).ToList() : new();

    // ------------------------------------------------------------------ install

    // Total is null while the size is unknown.
    public record InstallProgress(string What, long Done, long? Total);

    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    // Can be run again after a failure or cancel: finished model files are kept.
    public static async Task InstallAsync(IProgress<InstallProgress>? progress, CancellationToken ct)
    {
        Stop();
        Directory.CreateDirectory(RootDir);
        File.Delete(MarkerPath);

        var toolsDir = Path.Combine(RootDir, "tools");
        try
        {
            var zip = Path.Combine(toolsDir, "uv.zip");
            await DownloadFileAsync(UvUrl, zip, "installationsverktyg", progress, ct);
            ZipFile.ExtractToDirectory(zip, toolsDir, overwriteFiles: true);

            progress?.Report(new InstallProgress("Python", 0, null));
            await RunUvAsync(toolsDir, ct, "venv", "--clear", "--managed-python", "--python", PythonVersion, EnvDir);

            progress?.Report(new InstallProgress("Python-paket (tar några minuter)", 0, null));
            var lockFile = Path.Combine(toolsDir, "requirements.lock");
            File.WriteAllText(lockFile, ReadResource("requirements.lock"));
            await RunUvAsync(toolsDir, ct, "pip", "install", "--python", PythonExe,
                "--no-deps", "--require-hashes", "--only-binary", ":all:",
                "--index", "https://download.pytorch.org/whl/cpu", "--index-strategy", "unsafe-best-match",
                "-r", lockFile);
        }
        finally
        {
            // Only needed during installation, and the package cache is large.
            try { Directory.Delete(toolsDir, recursive: true); } catch { }
        }

        var files = new List<(string Repo, string File)>
        {
            (VoicesRepo, "config.json"), (VoicesRepo, "voices_manifest.json"),
            (G2pRepo, "g2p/lexicon.tsv"), (G2pRepo, "g2p/g2p_model.pt"),
        };
        files.AddRange(Catalog.Select(v => (VoicesRepo, $"voices/{v.Id}.pt")));
        files.AddRange(new[] { "kokoro_sv.pth", "models/Klara.pth", "models/Viktor.pth" }
            .Select(f => (VoicesRepo, f)));

        for (var i = 0; i < files.Count; i++)
        {
            var (repo, file) = files[i];
            var revision = Revisions[repo];
            // The revision is part of the path, so an updated model is never mixed with an old one.
            var dest = Path.Combine(ModelsDir, revision, repo, file.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(dest)) continue;
            await DownloadFileAsync(
                $"https://huggingface.co/Joakim/{repo}/resolve/{revision}/{string.Join('/', file.Split('/').Select(Uri.EscapeDataString))}",
                dest, $"röster, fil {i + 1} av {files.Count}", progress, ct);
        }

        progress?.Report(new InstallProgress("startar Kokoro för första gången", 0, null));
        await Task.Run(() => { lock (Gate) EnsureStarted(Volatile.Read(ref _stops)); }, ct).WaitAsync(ct);
        File.WriteAllText(MarkerPath, InstallVersion);
    }

    public static void Uninstall()
    {
        Stop();
        File.Delete(MarkerPath);
        if (Directory.Exists(RootDir)) Directory.Delete(RootDir, recursive: true);
    }

    private static async Task RunUvAsync(string toolsDir, CancellationToken ct, params string[] args)
    {
        var psi = NewProcess(Path.Combine(toolsDir, "uv.exe"), args);
        // Keep everything inside our folder and ignore the user's own uv settings.
        psi.Environment["UV_NO_CONFIG"] = "1";
        psi.Environment["UV_CACHE_DIR"] = Path.Combine(toolsDir, "cache");
        psi.Environment["UV_PYTHON_INSTALL_DIR"] = Path.Combine(RootDir, "python");
        psi.Environment["UV_PYTHON_INSTALL_BIN"] = "0";
        psi.Environment["UV_PYTHON_INSTALL_REGISTRY"] = "0";

        using var proc = Process.Start(psi) ?? throw new Exception("Kunde inte starta installationen.");
        using var reg = ct.Register(() => Kill(proc));
        proc.StandardInput.Close();
        var stdout = proc.StandardOutput.ReadToEndAsync();
        var stderr = proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        ct.ThrowIfCancellationRequested();
        await stdout;
        if (proc.ExitCode != 0)
            throw new Exception($"Installationen av Python misslyckades:\n{Tail(await stderr)}");
    }

    private static async Task DownloadFileAsync(string url, string dest, string what,
        IProgress<InstallProgress>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        var part = dest + ".part";

        using (var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            resp.EnsureSuccessStatusCode();
            var total = resp.Content.Headers.ContentLength;
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var dst = File.Create(part);
            var buffer = new byte[1 << 16];
            long done = 0, reported = 0;
            int read;
            while ((read = await src.ReadAsync(buffer, ct)) > 0)
            {
                await dst.WriteAsync(buffer.AsMemory(0, read), ct);
                done += read;
                if (done - reported < 1 << 20) continue;
                progress?.Report(new InstallProgress(what, reported = done, total));
            }
            if (total != null && done != total)
                throw new IOException($"Nedladdningen av {what} avbröts.");
        }

        File.Move(part, dest, overwrite: true);
    }

    // ------------------------------------------------------------------ worker

    private static readonly object Gate = new(); // one request at a time
    private static volatile Process? _worker;
    private static readonly StringBuilder WorkerLog = new();

    // Counts calls to Stop(). Whatever was asked for before a stop, including lines
    // still waiting for Gate, must not start a new worker after it.
    private static int _stops;
    private static readonly object StopLock = new();

    // Starts the worker in the background, so the first line doesn't have to wait.
    public static void WarmUp()
    {
        if (!IsInstalled) return;
        var stops = Volatile.Read(ref _stops);
        Task.Run(() =>
        {
            try { lock (Gate) EnsureStarted(stops); }
            catch { /* shown when the user plays a line */ }
        });
    }

    // Deliberately doesn't take the lock: it must be able to interrupt a render.
    public static void Stop()
    {
        Process? worker;
        lock (StopLock)
        {
            _stops++;
            worker = _worker;
            _worker = null;
        }
        if (worker == null) return;
        Kill(worker);
        try { worker.WaitForExit(3000); } catch { }
    }

    private static Process EnsureStarted(int stops)
    {
        if (Volatile.Read(ref _stops) != stops) throw new OperationCanceledException();
        if (_worker is { } running)
        {
            if (!running.HasExited) return running;
            _worker = null;
        }

        var script = Path.Combine(RootDir, "kokoro_worker.py");
        File.WriteAllText(script, ReadResource("kokoro_worker.py"));

        // utf8: kokoro-sv reads its Swedish word list with the system encoding otherwise.
        var psi = NewProcess(PythonExe, new[] { "-I", "-X", "utf8", "-W", "ignore", script }
            .Concat(Revisions.Select(r => $"{r.Key}={Path.Combine(ModelsDir, r.Value, r.Key)}")));
        psi.Environment["HF_HUB_OFFLINE"] = "1";

        lock (WorkerLog) WorkerLog.Clear();
        Process worker;
        lock (StopLock)
        {
            if (_stops != stops) throw new OperationCanceledException();
            worker = Process.Start(psi) ?? throw new Exception("Kunde inte starta Kokoro.");
            _worker = worker;
        }
        worker.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            lock (WorkerLog)
            {
                if (WorkerLog.Length > 20000) WorkerLog.Clear();
                WorkerLog.AppendLine(e.Data);
            }
        };
        worker.BeginErrorReadLine();

        using var timeout = new Timer(_ => Kill(worker), null, TimeSpan.FromMinutes(3), Timeout.InfiniteTimeSpan);
        ReadReply(worker); // answers when the model is loaded
        return worker;
    }

    private static byte[] ReadReply(Process worker)
    {
        var stream = worker.StandardOutput.BaseStream;
        var header = new List<byte>();
        for (int b; (b = stream.ReadByte()) != '\n';)
        {
            if (b < 0) throw WorkerGone(worker);
            header.Add((byte)b);
        }

        var reply = JObject.Parse(Encoding.ASCII.GetString(header.ToArray()));
        if (reply["error"] is { } error) throw new Exception("Kokoro: " + error);
        var pcm = new byte[reply.Value<int>("bytes")];
        try { stream.ReadExactly(pcm); }
        catch (EndOfStreamException) { throw WorkerGone(worker); }
        return pcm;
    }

    private sealed class WorkerDiedException : Exception
    {
        public WorkerDiedException(string message) : base(message) { }
    }

    // The worker's pipe closed. Stop() clears _worker before killing it, so then it
    // was on purpose (engine switched, program closing) and counts as a cancel.
    private static Exception WorkerGone(Process worker)
    {
        if (!ReferenceEquals(_worker, worker)) return new OperationCanceledException();
        _worker = null;

        var code = "okänd";
        try { if (worker.WaitForExit(3000)) code = $"0x{worker.ExitCode:X}"; } catch { }
        Kill(worker);

        string log;
        lock (WorkerLog) log = WorkerLog.ToString();
        var logPath = Path.Combine(RootDir, "kokoro.log");
        try { File.AppendAllText(logPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} avslutades oväntat, kod {code}\n{log}\n"); } catch { }
        return new WorkerDiedException(
            $"Kokoro avslutades oväntat (kod {code}). Försök igen, eller starta om ManusReader.\n\n" +
            $"Mer information finns i {logPath}");
    }

    private static ProcessStartInfo NewProcess(string exe, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = RootDir,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        return psi;
    }

    // The venv's python.exe starts the real Python as a child, hence the whole tree.
    private static void Kill(Process proc)
    {
        try { proc.Kill(entireProcessTree: true); } catch { }
    }

    private static string ReadResource(string name)
    {
        using var stream = typeof(Kokoro).Assembly.GetManifestResourceStream("Kokoro." + name)
            ?? throw new Exception($"{name} saknas i programmet.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static string Tail(string s) =>
        string.Join("\n", s.Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(6)).Trim();

    // ------------------------------------------------------------------ synthesis

    private static byte[] Request(string request, int stops, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var worker = EnsureStarted(stops);
        ct.ThrowIfCancellationRequested();
        try
        {
            var stdin = worker.StandardInput.BaseStream;
            stdin.Write(Encoding.UTF8.GetBytes(request));
            stdin.Flush();
        }
        catch (IOException) { throw WorkerGone(worker); }
        return ReadReply(worker);
    }

    // Renders a line to 16-bit mono PCM at SampleRate. Rate and pitch work as for
    // Piper: Kokoro has a speed setting but no pitch, so pitch is made by rendering
    // slower (or faster) and resampling back to the wanted length.
    public static byte[] RenderPcm(string text, VoiceProfile profile, CancellationToken ct = default)
    {
        if (!IsInstalled)
            throw new InvalidOperationException("Kokoro är inte nedladdat. Öppna TTS-inställningar.");

        var voice = Catalog.FirstOrDefault(v => v.Id == profile.KokoroVoiceName) ?? Catalog[0];
        var pitchFactor = Math.Pow(2, Math.Clamp(profile.Pitch / 5.0, -10, 10) / 12.0);
        var speed = (1 + Math.Clamp(profile.Rate, -50, 50) / 100.0) / pitchFactor;
        var request = JsonConvert.SerializeObject(new { text, voice = voice.Id, speed }) + "\n";

        var stops = Volatile.Read(ref _stops);
        byte[] pcm;
        lock (Gate)
        {
            // If the worker dies unexpectedly, start a new one and try once more.
            try { pcm = Request(request, stops, ct); }
            catch (WorkerDiedException) { pcm = Request(request, stops, ct); }
        }

        return Math.Abs(pitchFactor - 1) < 0.001 ? pcm : Piper.Resample(pcm, pitchFactor);
    }
}

public class KokoroTtsService : PcmTtsService
{
    public override bool IsConfigured => Kokoro.IsInstalled;
    protected override int SampleRate => Kokoro.SampleRate;

    protected override byte[] RenderPcm(string text, VoiceProfile profile, CancellationToken ct) =>
        Kokoro.RenderPcm(text, profile, ct);
}
