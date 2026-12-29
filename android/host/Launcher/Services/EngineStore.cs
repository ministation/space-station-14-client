using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Content.Android.Launcher.Models;

namespace Content.Android.Launcher.Services;

public class EngineException : Exception
{
    public EngineException(string message) : base(message)
    {
    }

    public EngineException(string message, Exception inner) : base(message, inner)
    {
    }
}

public sealed class EngineUnavailableException : EngineException
{
    public string Version { get; }

    public EngineUnavailableException(string version)
        : base($"Server engine {version} is not available for Android yet. Update the launcher and try again.")
    {
        Version = version;
    }
}

/// <summary>
/// Installs and caches per-version Android engine bundles under app-private storage,
/// mirroring the PC launcher: the server /info engine_version picks the bundle from the CDN manifest.
/// </summary>
public static class EngineStore
{
    public const string ManifestUrl = "https://cdn.ministation.ru/android/engine/manifest.json";
    public const string InstalledMarker = ".installed";

    private const string Tag = "SS14Engine";
    private const string TempSubdir = ".tmp";
    private const string CachedManifestFileName = "manifest.json";
    private const string UserAgent = "SS14.Launcher/61";
    private static readonly string[] RequiredFiles = { "Robust.Shared.dll", "Robust.Client.dll", "resources.zip" };

    private static readonly HttpClient Http = new(new SocketsHttpHandler(), disposeHandler: true) { Timeout = TimeSpan.FromMinutes(10) };
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static string GetEngineDir(string version) => Path.Combine(AppStorage.EngineCacheDir, version);

    public static bool TryGetInstalled(string? version, out string engineDir) =>
        TryGetInstalled(version, out engineDir, out _);

    private static bool TryGetInstalled(string? version, out string engineDir, out string installedSha)
    {
        engineDir = string.Empty;
        installedSha = string.Empty;
        try
        {
            var clean = NormalizeVersion(version);
            if (clean == null)
                return false;

            var dir = GetEngineDir(clean);
            if (!IsInstalledDir(dir, clean, out installedSha))
                return false;

            engineDir = dir;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static void InvalidateInstalled(string? version)
    {
        try
        {
            var clean = NormalizeVersion(version);
            if (clean == null)
                return;

            var marker = Path.Combine(GetEngineDir(clean), InstalledMarker);
            if (File.Exists(marker))
                File.Delete(marker);
            Log($"Invalidated installed marker for engine {clean}");
        }
        catch
        {
            // Best effort: a missing marker only means the next connect downloads again.
        }
    }

    /// <summary>
    /// Returns the installed engine directory for <paramref name="rawVersion"/>,
    /// downloading and verifying the bundle from the CDN manifest when it is not cached yet.
    /// </summary>
    public static async Task<string> EnsureEngineAsync(
        string? rawVersion,
        Action<int, string>? progress = null,
        CancellationToken cancel = default)
    {
        if (string.IsNullOrWhiteSpace(rawVersion))
        {
            LogError("Server /info did not report build.engine_version.");
            throw new EngineException("Server did not report an engine version. Update the launcher and try again.");
        }

        var version = NormalizeVersion(rawVersion);
        if (version == null)
        {
            var shown = rawVersion.Trim();
            if (shown.Length > 64)
                shown = shown[..64];
            LogError($"Server reported an invalid engine version: '{shown}'.");
            throw new EngineException($"Server reported an invalid engine version ({shown}). Update the launcher and try again.");
        }

        await Gate.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            CleanupTemp();
            progress?.Invoke(-1, $"Checking engine {version}...");
            EngineManifest manifest;
            try
            {
                manifest = await FetchManifestAsync(cancel).ConfigureAwait(false);
            }
            catch (Exception) when (!cancel.IsCancellationRequested && TryGetInstalled(version, out var offlineDir))
            {
                // Offline or CDN unreachable: keep playing with an already verified local install.
                Log($"Engine manifest unavailable; using installed engine {version}: {offlineDir}");
                progress?.Invoke(100, $"Engine {version} ready");
                return offlineDir;
            }

            if (!manifest.TryGet(version, out var entry))
            {
                if (TryGetInstalled(version, out var localDir))
                {
                    Log($"Engine {version} missing from manifest; using installed copy {localDir}");
                    progress?.Invoke(100, $"Engine {version} ready");
                    return localDir;
                }
                var available = string.Join(", ", manifest.Engines.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase));
                LogError($"Engine {version} is not in the manifest. Available: [{available}]");
                throw new EngineUnavailableException(version);
            }

            if (!TryValidateEntry(entry, out var entryError))
            {
                if (TryGetInstalled(version, out var localDir))
                {
                    LogError($"Manifest entry for engine {version} is invalid ({entryError}); using installed copy {localDir}");
                    progress?.Invoke(100, $"Engine {version} ready");
                    return localDir;
                }
                LogError($"Manifest entry for engine {version} is invalid: {entryError}");
                throw new EngineException($"Engine {version} has an invalid manifest entry. Update the launcher and try again.");
            }

            if (TryGetInstalled(version, out var installed, out var installedSha) &&
                string.Equals(installedSha, entry.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                Log($"Engine {version} already installed and matches manifest SHA-256: {installed}");
                progress?.Invoke(100, $"Engine {version} ready");
                return installed;
            }

            Log($"Engine {version} is not installed or bundle changed; installing manifest SHA-256 {entry.Sha256}");
            try
            {
                var engineDir = await InstallAsync(entry, progress, cancel).ConfigureAwait(false);
                progress?.Invoke(100, $"Engine {version} ready");
                return engineDir;
            }
            catch (Exception ex) when (!cancel.IsCancellationRequested)
            {
                // A failed update must never block launching an engine that is already installed and complete.
                if (TryGetInstalled(version, out var fallbackDir))
                {
                    LogError($"Engine {version} update failed ({ex.Message}); using installed copy {fallbackDir}");
                    progress?.Invoke(100, $"Engine {version} ready");
                    return fallbackDir;
                }
                throw;
            }
        }
        finally
        {
            Gate.Release();
        }
    }

    private static async Task<EngineManifest> FetchManifestAsync(CancellationToken cancel)
    {
        var cachePath = Path.Combine(AppStorage.EngineCacheDir, CachedManifestFileName);
        Exception? fetchError = null;

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, ManifestUrl);
            req.Headers.UserAgent.ParseAdd(UserAgent);
            req.Headers.TryAddWithoutValidation("Cache-Control", "no-cache");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            var json = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            var manifest = EngineManifest.Parse(json);
            if (manifest == null)
                throw new InvalidDataException("Engine manifest JSON is empty or malformed.");

            TryCacheManifest(cachePath, json);
            Log($"Engine manifest fetched from {ManifestUrl}: {manifest.Engines.Count} engine(s)");
            return manifest;
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            fetchError = new TimeoutException("Engine manifest request timed out.");
            LogError("Engine manifest request timed out; trying cached manifest.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            fetchError = ex;
            LogError($"Engine manifest fetch failed: {ex.Message}; trying cached manifest.");
        }

        if (File.Exists(cachePath))
        {
            try
            {
                var cachedJson = await File.ReadAllTextAsync(cachePath, cancel).ConfigureAwait(false);
                var cached = EngineManifest.Parse(cachedJson);
                if (cached != null)
                {
                    Log($"Using cached engine manifest ({cached.Engines.Count} engine(s)) after CDN failure");
                    return cached;
                }

                LogError("Cached engine manifest is malformed; ignoring it.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogError($"Failed to read cached engine manifest: {ex.Message}");
            }
        }

        throw new EngineException(
            "Could not load the Android engine manifest. Check your internet connection and try again.",
            fetchError ?? new IOException("No engine manifest available."));
    }

    private static void TryCacheManifest(string cachePath, string json)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
            var tempPath = cachePath + ".tmp";
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, cachePath, true);
        }
        catch (Exception ex)
        {
            Log($"Failed to cache engine manifest: {ex.Message}");
        }
    }

    private static bool TryValidateEntry(EngineManifestEntry entry, out string error)
    {
        if (!Uri.TryCreate(entry.Url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            error = "url is not an absolute http(s) URL";
            return false;
        }

        if (entry.Sha256.Length != 64 || !entry.Sha256.All(Uri.IsHexDigit))
        {
            error = "sha256 is not 64 hex characters";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private static async Task<string> InstallAsync(
        EngineManifestEntry entry,
        Action<int, string>? progress,
        CancellationToken cancel)
    {
        var enginesRoot = AppStorage.EngineCacheDir;
        Directory.CreateDirectory(enginesRoot);
        var tempRoot = Path.Combine(enginesRoot, TempSubdir);
        Directory.CreateDirectory(tempRoot);
        var id = Guid.NewGuid().ToString("N");
        var tempZip = Path.Combine(tempRoot, $"{entry.Version}-{id}.zip");
        var tempDir = Path.Combine(tempRoot, $"{entry.Version}-{id}");
        var finalDir = GetEngineDir(entry.Version);

        try
        {
            Log($"Downloading engine {entry.Version} from {entry.Url} (expected {entry.Size} bytes)");
            progress?.Invoke(0, $"Downloading engine {entry.Version}... 0%");
            var downloadWatch = System.Diagnostics.Stopwatch.StartNew();
            long downloaded = 0;

            using (var req = new HttpRequestMessage(HttpMethod.Get, entry.Url))
            {
                req.Headers.UserAgent.ParseAdd(UserAgent);
                using var stallCts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                stallCts.CancelAfter(TimeSpan.FromSeconds(20));
                using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, stallCts.Token).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();

                var total = resp.Content.Headers.ContentLength ?? entry.Size;
                if (total <= 0)
                    total = entry.Size;

                await using var input = await resp.Content.ReadAsStreamAsync(stallCts.Token).ConfigureAwait(false);
                await using var output = new FileStream(tempZip, FileMode.Create, FileAccess.Write, FileShare.None, 131072, useAsync: true);
                var buffer = ArrayPool<byte>.Shared.Rent(131072);
                try
                {
                    var reportWatch = System.Diagnostics.Stopwatch.StartNew();
                    int read;
                    while (true)
                    {
                        stallCts.CancelAfter(TimeSpan.FromSeconds(20));
                        read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), stallCts.Token).ConfigureAwait(false);
                        if (read <= 0)
                            break;
                        await output.WriteAsync(buffer.AsMemory(0, read), cancel).ConfigureAwait(false);
                        downloaded += read;
                        if (reportWatch.ElapsedMilliseconds < 200)
                            continue;

                        reportWatch.Restart();
                        if (total > 0)
                        {
                            var pct = (int)Math.Min(99, downloaded * 100 / total);
                            progress?.Invoke(pct, $"Downloading engine {entry.Version}... {pct}%");
                        }
                        else
                        {
                            progress?.Invoke(-1, $"Downloading engine {entry.Version}... {downloaded / 1048576.0:F1} MB");
                        }
                    }

                    await output.FlushAsync(cancel).ConfigureAwait(false);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }

            progress?.Invoke(100, $"Downloading engine {entry.Version}... 100%");
            Log($"Engine {entry.Version} downloaded: {downloaded} bytes in {downloadWatch.Elapsed.TotalSeconds:F1}s");

            if (entry.Size > 0 && downloaded != entry.Size)
            {
                LogError($"Engine {entry.Version} size mismatch: expected {entry.Size}, got {downloaded} bytes.");
                throw new EngineException(
                    $"Engine {entry.Version} download is incomplete ({downloaded} of {entry.Size} bytes). Check your connection and try again.");
            }

            progress?.Invoke(-1, $"Verifying engine {entry.Version}...");
            var actualSha = await ComputeSha256Async(tempZip, cancel).ConfigureAwait(false);
            if (!string.Equals(actualSha, entry.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                LogError($"Engine {entry.Version} SHA-256 mismatch: expected {entry.Sha256}, got {actualSha}.");
                throw new EngineException(
                    $"Engine {entry.Version} download failed verification (SHA-256 mismatch). Check your connection and try again.");
            }

            Log($"Engine {entry.Version} SHA-256 verified: {actualSha}");
            progress?.Invoke(-1, $"Installing engine {entry.Version}...");
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
            Directory.CreateDirectory(tempDir);

            try
            {
                ZipFile.ExtractToDirectory(tempZip, tempDir, overwriteFiles: true);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException)
            {
                LogError($"Failed to extract engine {entry.Version} archive: {ex.Message}");
                throw new EngineException($"Engine {entry.Version} archive could not be extracted: {ex.Message}", ex);
            }

            foreach (var required in RequiredFiles)
            {
                var requiredPath = Path.Combine(tempDir, required);
                if (!File.Exists(requiredPath) || new FileInfo(requiredPath).Length == 0)
                {
                    LogError($"Engine {entry.Version} bundle is missing required file: {required}");
                    throw new EngineException(
                        $"Engine {entry.Version} bundle is incomplete (missing {required}). Update the launcher or try again later.");
                }
            }

            await File.WriteAllTextAsync(
                Path.Combine(tempDir, InstalledMarker),
                $"{entry.Version}\n{actualSha}\n",
                cancel).ConfigureAwait(false);

            // Swap under Gate; keep the previous copy until the new one is in place so an
            // interrupted update never leaves an empty engine folder behind.
            var backupDir = Path.Combine(tempRoot, $"{entry.Version}-{id}.old");
            var movedOld = false;
            try
            {
                if (Directory.Exists(finalDir))
                {
                    Directory.Move(finalDir, backupDir);
                    movedOld = true;
                }
                Directory.Move(tempDir, finalDir);
                if (movedOld)
                    TryDeleteDir(backupDir);
            }
            catch
            {
                if (movedOld && !Directory.Exists(finalDir) && Directory.Exists(backupDir))
                    Directory.Move(backupDir, finalDir);
                throw;
            }

            Log($"Engine {entry.Version} installed: {finalDir}");
            return finalDir;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogError($"Engine {entry.Version} install failed: {ex.Message}");
            throw;
        }
        finally
        {
            TryDeleteFile(tempZip);
            TryDeleteDir(tempDir);
        }
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken cancel)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, useAsync: true);
        using var sha = SHA256.Create();
        var hash = await sha.ComputeHashAsync(stream, cancel).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static bool IsInstalledDir(string dir, string version, out string installedSha)
    {
        installedSha = string.Empty;
        var markerPath = Path.Combine(dir, InstalledMarker);
        if (!File.Exists(markerPath))
            return false;

        foreach (var required in RequiredFiles)
        {
            var requiredPath = Path.Combine(dir, required);
            if (!File.Exists(requiredPath) || new FileInfo(requiredPath).Length == 0)
                return false;
        }

        try
        {
            var marker = File.ReadAllText(markerPath);
            var newline = marker.IndexOf('\n');
            var markerVersion = (newline >= 0 ? marker[..newline] : marker).Trim();
            if (!string.Equals(markerVersion, version, StringComparison.Ordinal) || newline < 0)
                return false;

            installedSha = marker[(newline + 1)..].Trim();
            return installedSha.Length == 64;
        }
        catch
        {
            return false;
        }
    }

    private static string? NormalizeVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
            return null;
        var clean = version.Trim();
        if (clean.Length == 0 || clean.Length > 64 || clean == "." || clean == "..")
            return null;
        foreach (var c in clean)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c == '.' || c == '-' || c == '_'))
                return null;
        }

        return clean;
    }

    private static void CleanupTemp()
    {
        try
        {
            var tempRoot = Path.Combine(AppStorage.EngineCacheDir, TempSubdir);
            if (!Directory.Exists(tempRoot))
                return;
            foreach (var dir in Directory.EnumerateDirectories(tempRoot))
                TryDeleteDir(dir);
            foreach (var file in Directory.EnumerateFiles(tempRoot))
                TryDeleteFile(file);
        }
        catch
        {
            // Stale temp files are harmless and are cleaned on the next attempt.
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
        }
    }

    private static void TryDeleteDir(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, true);
        }
        catch
        {
        }
    }

    private static void Log(string message)
    {
        global::Android.Util.Log.Info(Tag, message);
        CrashReporter.AppendLauncherLog("Engine", message);
    }

    private static void LogError(string message)
    {
        global::Android.Util.Log.Error(Tag, message);
        CrashReporter.AppendLauncherLog("Engine", message);
    }
}
