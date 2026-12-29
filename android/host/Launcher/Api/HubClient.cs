using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Content.Android.Launcher.Models;
using Content.Android.Launcher.Utility;

namespace Content.Android.Launcher.Api;

public sealed class HubClient
{
    // Native .NET sockets: Happy Eyeballs IPv4 fallback works, no Java HttpURLConnection IPv6/SSL stalls.
    private static readonly HttpClient Http = new(new SocketsHttpHandler(), disposeHandler: true)
    {
        Timeout = TimeSpan.FromSeconds(15)
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    private static readonly string[] DefaultHubs =
    {
        "https://hub.fallback.spacestation14.com/",
        "https://hub.spacestation14.com/",
    };

    // Static mirror on our own CDN (91.214.69.111, same host players reach for game/content).
    private const string MiniStationHubMirrorUrl = "https://cdn.ministation.ru/android/hub/servers.json";

    public async Task<List<ServerListEntry>> FetchAllServersAsync(IEnumerable<string>? hubUrls, CancellationToken ct = default)
    {
        var hubs = new List<string>();
        foreach (var raw in (hubUrls ?? Array.Empty<string>()).Concat(DefaultHubs))
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var url = raw.Trim();
            if (!url.EndsWith('/')) url += "/";
            if (!hubs.Contains(url, StringComparer.OrdinalIgnoreCase))
                hubs.Add(url);
        }

        var endpoints = hubs.Select(h => h + "api/servers").ToList();
        if (!endpoints.Contains(MiniStationHubMirrorUrl, StringComparer.OrdinalIgnoreCase))
            endpoints.Add(MiniStationHubMirrorUrl);

        // Query all sources concurrently: a slow or blocked route must not delay the others.
        var tasks = endpoints.Select(e => FetchOneHubAsync(e, ct)).ToArray();
        var results = await Task.WhenAll(tasks);

        var result = new Dictionary<string, ServerListEntry>(StringComparer.OrdinalIgnoreCase);
        Exception? lastError = null;
        foreach (var (entries, error) in results)
        {
            if (entries == null)
            {
                lastError = error ?? lastError;
                continue;
            }
            foreach (var entry in entries)
            {
                if (string.IsNullOrWhiteSpace(entry.Address)) continue;
                if (!result.ContainsKey(entry.Address))
                    result[entry.Address] = entry;
            }
        }

        if (result.Count == 0)
            throw new HttpRequestException($"Could not load servers from any source ({endpoints.Count} tried): {lastError?.Message}", lastError);

        return new List<ServerListEntry>(result.Values);
    }

    private static async Task<(ServerListEntry[]? Entries, Exception? Error)> FetchOneHubAsync(string endpoint, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(12));

            var entries = await Http.GetFromJsonAsync<ServerListEntry[]>(endpoint, JsonOptions, cts.Token);
            if (entries != null)
                global::Android.Util.Log.Info("SS14Launcher", $"Fetched {entries.Length} server entries from {endpoint}");
            return (entries, null);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            global::Android.Util.Log.Warn("SS14Launcher", $"Failed to fetch servers from {endpoint}: {ex.GetType().Name}: {ex.Message}");
            return (null, ex);
        }
    }

    public async Task<ServerStatus?> FetchServerStatusAsync(string address, CancellationToken ct = default)
    {
        if (!UriHelper.TryParseSs14Uri(address, out var uri))
            return null;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(8));
            var url = UriHelper.GetServerStatusAddress(uri).ToString();
            return await Http.GetFromJsonAsync<ServerStatus>(url, JsonOptions, cts.Token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            global::Android.Util.Log.Warn("SS14Launcher", $"Status query failed for {address}: {ex.Message}");
            return null;
        }
    }

    public async Task<ServerInfo?> FetchServerInfoAsync(string address, string? fallbackHubUrl = null, CancellationToken ct = default)
    {
        if (!UriHelper.TryParseSs14Uri(address, out var parsedAddress))
        {
            global::Android.Util.Log.Error("SS14Launcher", $"Invalid SS14 URI: {address}");
            return null;
        }

        var infoAddr = UriHelper.GetServerInfoAddress(parsedAddress);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            // [SolomonNumb1] extended 25s timeout for direct server pings to accommodate high latency mobile networks
            cts.CancelAfter(TimeSpan.FromSeconds(25));

            global::Android.Util.Log.Info("SS14Launcher", $"Querying direct server info: {infoAddr}");
            var info = await Http.GetFromJsonAsync<ServerInfo>(infoAddr, JsonOptions, cts.Token);
            if (info != null)
            {
                PostProcessServerInfo(info, parsedAddress);
                global::Android.Util.Log.Info("SS14Launcher", $"Direct server info succeeded: connect={info.ConnectAddress}, acz={info.Build?.Acz}, manifest={info.Build?.ManifestUrl}");
                return info;
            }
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("SS14Launcher", $"Direct /info query to {infoAddr} failed: {ex.Message}");
        }

        var fallbackHubs = new List<string>();
        if (!string.IsNullOrWhiteSpace(fallbackHubUrl))
            fallbackHubs.Add(fallbackHubUrl.Trim());
        fallbackHubs.AddRange(DefaultHubs);

        foreach (var rawHub in fallbackHubs.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var hub = rawHub.EndsWith('/') ? rawHub : rawHub + "/";
            try
            {
                var hubInfoUrl = $"{hub}api/servers/info?url={Uri.EscapeDataString(parsedAddress.ToString())}";
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(10));

                global::Android.Util.Log.Info("SS14Launcher", $"Querying hub server info: {hubInfoUrl}");
                var info = await Http.GetFromJsonAsync<ServerInfo>(hubInfoUrl, JsonOptions, cts.Token);
                if (info != null)
                {
                    PostProcessServerInfo(info, parsedAddress);
                    global::Android.Util.Log.Info("SS14Launcher", $"Hub server info succeeded ({hub}): connect={info.ConnectAddress}, acz={info.Build?.Acz}");
                    return info;
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                global::Android.Util.Log.Warn("SS14Launcher", $"Hub server info query failed ({hub}): {ex.GetType().Name}: {ex.Message}");
            }
        }

        return null;
    }

    public static void PostProcessServerInfo(ServerInfo info, Uri serverAddress)
    {
        if (info.Build is { } buildInfo && (buildInfo.Acz || string.IsNullOrEmpty(buildInfo.DownloadUrl)))
        {
            var acz = buildInfo.Acz;
            var apiAddress = UriHelper.GetServerApiAddress(serverAddress);

            if (string.IsNullOrEmpty(buildInfo.DownloadUrl))
                buildInfo.DownloadUrl = new Uri(apiAddress, "client.zip").ToString();

            if (acz)
            {
                if (string.IsNullOrEmpty(buildInfo.ManifestUrl))
                    buildInfo.ManifestUrl = new Uri(apiAddress, "manifest.txt").ToString();

                if (string.IsNullOrEmpty(buildInfo.ManifestDownloadUrl))
                    buildInfo.ManifestDownloadUrl = new Uri(apiAddress, "download").ToString();
            }
        }
    }
}
