using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;

namespace WGS.Games;

/// <summary>
/// Auto-install helpers for the Minecraft family. Each loader has its own ecosystem:
/// vanilla/Paper are plain jar downloads from public APIs, Forge needs its own installer run
/// as a subprocess, Fabric exposes a ready-to-run server jar directly, and Spigot has to be
/// compiled locally from source via its official BuildTools.jar.
/// </summary>
public static class MinecraftInstallHelper
{
    // Jenkins (hub.spigotmc.org) and some other hosts return 403 for requests with no
    // User-Agent at all, treating them as bots.
    private static readonly HttpClient _http = CreateHttpClient();
    private const string MojangManifestUrl = "https://launchermeta.mojang.com/mc/game/version_manifest_v2.json";

    private static HttpClient CreateHttpClient()
    {
        var http = new HttpClient();
        http.DefaultRequestHeaders.UserAgent.ParseAdd("WGS-WindowsGameServer/1.0");
        return http;
    }

    public static async Task<string?> GetLatestReleaseVersionAsync()
    {
        try
        {
            var json = await _http.GetStringAsync(MojangManifestUrl);
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.GetProperty("latest").GetProperty("release").GetString();
        }
        catch { return null; }
    }

    public static async Task<string?> GetVanillaServerJarUrlAsync(string version)
    {
        try
        {
            var manifestJson = await _http.GetStringAsync(MojangManifestUrl);
            using var manifest = JsonDocument.Parse(manifestJson);
            string? versionUrl = null;
            foreach (var v in manifest.RootElement.GetProperty("versions").EnumerateArray())
            {
                if (v.GetProperty("id").GetString() == version)
                {
                    versionUrl = v.GetProperty("url").GetString();
                    break;
                }
            }
            if (versionUrl == null) return null;

            var versionJson = await _http.GetStringAsync(versionUrl);
            using var versionDoc = JsonDocument.Parse(versionJson);
            return versionDoc.RootElement.GetProperty("downloads").GetProperty("server").GetProperty("url").GetString();
        }
        catch { return null; }
    }

    public static async Task<string?> GetPaperJarUrlAsync(string version)
    {
        try
        {
            // PaperMC sunset its old v2 download API (api.papermc.io now answers HTTP 410, so Paper
            // downloads silently stopped working). Downloads come from the Fill v3 API now; the
            // "latest" build endpoint returns the jar URL directly under downloads["server:default"].
            var json = await _http.GetStringAsync($"https://fill.papermc.io/v3/projects/paper/versions/{version}/builds/latest");
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.GetProperty("downloads").GetProperty("server:default").GetProperty("url").GetString();
        }
        catch { return null; }
    }

    public static async Task<string?> GetForgeInstallerUrlAsync(string mcVersion)
    {
        try
        {
            var json = await _http.GetStringAsync("https://files.minecraftforge.net/net/minecraftforge/forge/promotions_slim.json");
            using var doc = JsonDocument.Parse(json);
            var promos = doc.RootElement.GetProperty("promos");

            string? forgeVersion = null;
            foreach (var key in new[] { $"{mcVersion}-recommended", $"{mcVersion}-latest" })
                if (promos.TryGetProperty(key, out var v)) { forgeVersion = v.GetString(); break; }

            if (forgeVersion == null) return null;
            return $"https://maven.minecraftforge.net/net/minecraftforge/forge/{mcVersion}-{forgeVersion}/forge-{mcVersion}-{forgeVersion}-installer.jar";
        }
        catch { return null; }
    }

    /// <summary>NeoForge is a fork of Forge and uses the identical installer mechanism —
    /// same --installServer flow, same win_args.txt/unix_args.txt output. Version list comes
    /// from NeoForge's own Maven metadata API — the newest build for a Minecraft version is
    /// picked by parsing the numeric build number rather than trusting the API's array order,
    /// which isn't a documented guarantee.</summary>
    public static async Task<string?> GetNeoForgeInstallerUrlAsync(string mcVersion)
    {
        try
        {
            var json = await _http.GetStringAsync("https://maven.neoforged.net/api/maven/versions/releases/net/neoforged/neoforge");
            using var doc = JsonDocument.Parse(json);
            var versions = doc.RootElement.GetProperty("versions");

            // Minecraft "1.21.4" -> NeoForge "21.4.x" (drop the leading "1."; "1.21" -> "21.0.x").
            // Since 2026 Minecraft uses year-based versions: "26.3" -> NeoForge "26.3.0.x", "26.1.2" -> "26.1.2.x".
            // Two-part versions such as "26.3" used to be rejected, so a NeoForge install with no version set
            // (latest release) always failed with "No NeoForge build found".
            var parts = mcVersion.Split('.');
            string prefix;
            if (parts[0] == "1")
            {
                if (parts.Length < 2) return null;
                prefix = $"{parts[1]}.{(parts.Length >= 3 ? parts[2] : "0")}.";
            }
            else
            {
                if (parts.Length < 2) return null;
                prefix = $"{parts[0]}.{parts[1]}.{(parts.Length >= 3 ? parts[2] : "0")}.";
            }

            // Newest build, preferring full releases over alpha/beta builds (the 26.x series also lists
            // snapshot alphas such as "26.1.0.0-alpha.1+snapshot-1").
            string? match = null;
            var best = (stable: false, build: -1);
            foreach (var v in versions.EnumerateArray())
            {
                var s = v.GetString();
                if (s == null || !s.StartsWith(prefix)) continue;
                var rest = s[prefix.Length..];
                var buildStr = rest.Split('-', '+')[0];
                if (!int.TryParse(buildStr, out var build)) continue;
                var stable = !rest.Contains('-') && !rest.Contains('+');
                if (stable && !best.stable || stable == best.stable && build > best.build) { best = (stable, build); match = s; }
            }
            if (match == null) return null;

            return $"https://maven.neoforged.net/releases/net/neoforged/neoforge/{match}/neoforge-{match}-installer.jar";
        }
        catch { return null; }
    }

    /// <summary>Fabric exposes a ready-to-run server jar directly via its meta API — no
    /// installer subprocess needed, unlike Forge.</summary>
    public static async Task<string?> GetFabricServerJarUrlAsync(string mcVersion)
    {
        try
        {
            var loaderJson = await _http.GetStringAsync($"https://meta.fabricmc.net/v2/versions/loader/{mcVersion}");
            using var loaderDoc = JsonDocument.Parse(loaderJson);
            var loaders = loaderDoc.RootElement;
            if (loaders.GetArrayLength() == 0) return null;
            var loaderVersion = loaders[0].GetProperty("loader").GetProperty("version").GetString();

            var installerJson = await _http.GetStringAsync("https://meta.fabricmc.net/v2/versions/installer");
            using var installerDoc = JsonDocument.Parse(installerJson);
            var installers = installerDoc.RootElement;
            if (installers.GetArrayLength() == 0) return null;
            var installerVersion = installers[0].GetProperty("version").GetString();

            return $"https://meta.fabricmc.net/v2/versions/loader/{mcVersion}/{loaderVersion}/{installerVersion}/server/jar";
        }
        catch { return null; }
    }

    public static async Task DownloadFileAsync(string url, string destPath, Action<string> log)
    {
        log($"[Minecraft] Downloading {url} ...");
        using var stream = await _http.GetStreamAsync(url);
        using var file = File.Create(destPath);
        await stream.CopyToAsync(file);
        log("[Minecraft] Download complete.");
    }

    /// <summary>Runs `java -jar jarPath args` in workDir, streaming output through log. Used for
    /// Forge's installer and Spigot's BuildTools — both are real Java subprocesses, not just a
    /// file download.</summary>
    public static async Task<bool> RunJavaAsync(string jarPath, string args, string workDir, Action<string> log, int timeoutMinutes = 10, string javaExe = "java")
    {
        var psi = new ProcessStartInfo
        {
            FileName = string.IsNullOrWhiteSpace(javaExe) ? "java" : javaExe,
            Arguments = $"-jar \"{jarPath}\" {args}",
            WorkingDirectory = workDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        using var proc = new Process { StartInfo = psi };

        // BuildTools/installers can spam thousands of lines per second (decompiling classes).
        // The UI's log sink marshals onto the UI thread synchronously per call, so calling it
        // once per line here would hammer the UI thread hard enough to freeze the whole app,
        // including buttons on completely unrelated servers. Batch lines and flush periodically
        // instead of once per line.
        var buffer = new System.Collections.Concurrent.ConcurrentQueue<string>();
        void Flush()
        {
            if (buffer.IsEmpty) return;
            var lines = new List<string>();
            while (buffer.TryDequeue(out var line)) lines.Add(line);
            if (lines.Count > 0) log(string.Join("\n", lines));
        }
        using var flushTimer = new System.Threading.Timer(_ => Flush(), null, 200, 200);

        proc.OutputDataReceived += (_, e) => { if (e.Data != null) buffer.Enqueue(e.Data); };
        proc.ErrorDataReceived  += (_, e) => { if (e.Data != null) buffer.Enqueue(e.Data); };

        try { proc.Start(); }
        catch (Exception ex) { log($"[Minecraft] Couldn't start java — is it installed and on PATH? ({ex.Message})"); return false; }

        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        var completed = await Task.Run(() => proc.WaitForExit(timeoutMinutes * 60 * 1000));
        Flush();
        if (!completed)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            log("[Minecraft] Process timed out.");
            return false;
        }
        return proc.ExitCode == 0;
    }

    /// <summary>Vanilla Mojang server jars (and everything built on them) refuse to start at all
    /// until the EULA is accepted in this exact file — without it the server silently exits.</summary>
    public static void WriteEulaIfMissing(string installPath)
    {
        var eulaPath = Path.Combine(installPath, "eula.txt");
        if (!File.Exists(eulaPath))
            File.WriteAllText(eulaPath, "eula=true\n");
    }

    /// <summary>Finds the most recently written file matching a glob (e.g. "spigot-*.jar") —
    /// used when the build/install step doesn't let us predict the exact output filename.</summary>
    public static string? FindNewestFile(string dir, string searchPattern)
        => Directory.Exists(dir)
            ? Directory.GetFiles(dir, searchPattern).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault()
            : null;
}
