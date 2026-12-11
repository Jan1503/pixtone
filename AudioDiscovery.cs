using System.Collections.Concurrent;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Text.Json;

namespace PixTone;

/// <summary>One audio board, from its HTTP <c>/status</c> page on port 5000.</summary>
public sealed class AudioAnnouncement
{
    public const string KindValue = "verpixeld-audio";

    public string Kind { get; init; } = KindValue;
    public string Host { get; init; } = "";
    public string Name { get; init; } = "";
    public string Version { get; init; } = "";
    public int UdpPort { get; init; } = PixToneProtocol.Port;
    public int WebPort { get; init; } = PixToneProtocol.WebPort;
    /// <summary>UDP port for <c>VPIC</c>. 0 means the board takes the preview on <see cref="UdpPort"/>.</summary>
    public int PicturePort { get; init; }

    /// <summary>The board takes the wall picture as JPEG in its real size ('VJPG', "jpg":1 in /status).</summary>
    public bool Jpeg { get; init; }

    /// <summary>
    ///     What the board can show ("screen" in /status): 0 none (a speaker), 1 a small text screen (title and
    ///     clock), 2 a full panel (the default when the field is missing). Below 2 the host sends no pictures,
    ///     covers or lists.
    /// </summary>
    public int Screen { get; init; } = 2;

    /// <summary>
    ///     The board shows the wall's live picture right now ("wall":1 in /status): it gets the picture even
    ///     while music or radio play, when the host otherwise keeps it home.
    /// </summary>
    public bool ShowsWall { get; init; }

    /// <summary>The board wants every audio packet twice ("dup":1, Wi-Fi boards that place by sample index).</summary>
    public bool Redundant { get; init; }

    /// <summary>How much later the second copy should come ("dupms", default 45 ms).</summary>
    public int RedundantDelayMs { get; init; } = PixToneSender.RedundancyDefaultMs;
    public int Volume { get; init; }
    public bool Muted { get; init; }
    /// <summary>Seconds since the board started ("up"); a smaller value than before means it restarted.</summary>
    public int Uptime { get; init; }
    /// <summary>
    ///     How long a sample stays in the board before it plays ("lat": jitter cushion + DMA, ms); 0 when the
    ///     board does not say. Wi-Fi boards grow it after dropouts.
    /// </summary>
    public int LatencyMs { get; init; }
    public string Via { get; init; } = "";

    /// <summary>What the board is ("board" in /status: "p4", "linux", an ESP32 name); empty on the RP2350 boards.</summary>
    public string Board { get; init; } = "";

    /// <summary>Wi-Fi signal in dBm ("rssi"); 0 when the board does not say or is on a cable.</summary>
    public int Rssi { get; init; }

    /// <summary>"lan", "wifi" or "" when the board does not say how it is connected.</summary>
    public string Link { get; init; } = "";

    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Host : Name;
}

/// <summary>Finds audio boards the same way PixPlane finds panels: GET /status on port 5000.</summary>
public static class AudioDiscovery
{
    public static async Task<AudioAnnouncement?> QueryStatusAsync(string host, int webPort = PixToneProtocol.WebPort,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(host)) return null;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(800) };
            using var resp = await http.GetAsync($"http://{host}:{webPort}/status", ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return TryParseStatusJson(body, host, "http", out var board) ? board : null;
        }
        catch { return null; }
    }

    public static async Task<IReadOnlyList<AudioAnnouncement>> ScanAsync(
        TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var wait = timeout ?? TimeSpan.FromSeconds(2);
        var found = new ConcurrentDictionary<string, AudioAnnouncement>(StringComparer.OrdinalIgnoreCase);
        var ips = SubnetHosts();
        using var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(250) };
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(wait);
        try
        {
            await Parallel.ForEachAsync(ips, new ParallelOptions
            {
                MaxDegreeOfParallelism = 32,
                CancellationToken = cts.Token
            }, async (ip, token) =>
            {
                try
                {
                    using var resp = await http.GetAsync($"http://{ip}:{PixToneProtocol.WebPort}/status", token)
                        .ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode) return;
                    var body = await resp.Content.ReadAsStringAsync(token).ConfigureAwait(false);
                    if (TryParseStatusJson(body, ip, "http", out var board))
                        found.TryAdd(board.Host, board);
                }
                catch { /* not a board */ }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }

        return found.Values.OrderBy(b => b.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static bool TryParseStatusJson(string json, string host, string via, out AudioAnnouncement board)
    {
        board = null!;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            var kind = Str(r, "kind");
            var ip = Str(r, "ip");
            if (string.IsNullOrEmpty(ip)) ip = host;
            // An LED wall that also plays sound (verpixeld-receiver) says so in an "audio" part of its status.
            if (r.TryGetProperty("audio", out var part) && part.ValueKind == JsonValueKind.Object)
            {
                board = new AudioAnnouncement
                {
                    Host = ip,
                    Name = Str(r, "name"),
                    Version = Str(r, "ver"),
                    UdpPort = Int(part, "udp", PixToneProtocol.Port),
                    WebPort = Int(r, "web", PixToneProtocol.WebPort),
                    Screen = 0,
                    Volume = Int(part, "vol", 70),
                    Muted = Int(part, "mute", 0) != 0,
                    Uptime = Int(r, "up", 0),
                    LatencyMs = Math.Clamp(Int(part, "lat", 0), 0, 2000),
                    Via = via,
                    Board = Str(r, "board")
                };
                return !string.IsNullOrEmpty(board.Host);
            }

            if (!string.Equals(kind, AudioAnnouncement.KindValue, StringComparison.OrdinalIgnoreCase))
                return false;
            board = new AudioAnnouncement
            {
                Kind = kind,
                Host = ip,
                Name = Str(r, "host"),
                Version = Str(r, "ver"),
                UdpPort = Int(r, "udp", PixToneProtocol.Port),
                WebPort = Int(r, "web", PixToneProtocol.WebPort),
                PicturePort = Int(r, "pic", 0),
                Jpeg = Int(r, "jpg", 0) != 0,
                Screen = Math.Clamp(Int(r, "screen", 2), 0, 2),
                ShowsWall = Int(r, "wall", 0) != 0,
                Redundant = Int(r, "dup", 0) != 0,
                RedundantDelayMs = Math.Clamp(Int(r, "dupms", PixToneSender.RedundancyDefaultMs), 8, PixToneSender.RedundancyMaxMs),
                Volume = Int(r, "vol", 70),
                Muted = Int(r, "mute", 0) != 0,
                Uptime = Int(r, "up", 0),
                LatencyMs = Math.Clamp(Int(r, "lat", 0), 0, 2000),
                Via = via,
                Board = Str(r, "board"),
                Rssi = Math.Clamp(Int(r, "rssi", 0), -120, 0),
                Link = LinkOf(r)
            };
            return !string.IsNullOrEmpty(board.Host);
        }
        catch { return false; }
    }

    private static HashSet<string> SubnetHosts()
    {
        var ips = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;
                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
                    var bytes = ua.Address.GetAddressBytes();
                    var mask = ua.IPv4Mask?.GetAddressBytes();
                    if (mask is not { Length: 4 }) continue;
                    if (mask[0] != 255 || mask[1] != 255 || mask[2] != 255) continue;
                    var prefix = $"{bytes[0]}.{bytes[1]}.{bytes[2]}.";
                    for (var i = 1; i <= 254; i++) ips.Add(prefix + i);
                }
            }
        }
        catch { /* no interfaces */ }
        return ips;
    }

    /// <summary>
    ///     The RP2350 boards sit on a cable ("link" is the PHY state), the P4 names its interface ("lan" or
    ///     "wifi"), the others only tell their Wi-Fi signal.
    /// </summary>
    private static string LinkOf(JsonElement r)
    {
        if (r.TryGetProperty("link", out var l) && l.ValueKind == JsonValueKind.Number) return "lan";
        if (Str(r, "lan").Length > 0) return "lan";
        if (Str(r, "wifi").Length > 0 || Str(r, "ssid").Length > 0 || Int(r, "rssi", 0) != 0) return "wifi";
        return "";
    }

    private static string Str(JsonElement r, string name) =>
        r.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : "";

    private static int Int(JsonElement r, string name, int fallback)
    {
        if (!r.TryGetProperty(name, out var p)) return fallback;
        return p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var n) ? n : fallback;
    }
}
