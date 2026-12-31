using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;

namespace TabloFireTv;

/// <summary>
/// Pause and rewind for the free streaming channels.
///
/// An antenna channel's playlist keeps about the last hour, on the Tablo. A free channel comes from a
/// CDN that keeps only the last 36-60 seconds, so any longer pause lost its place. While one is being
/// watched, this copies its video to the Fire TV's own storage and serves a longer playlist to the
/// player. Nothing is transcoded.
///
/// A Fire TV Stick has little room, so what is kept is bounded by size as well as time: at most a
/// third of the free space. One channel at a time; starting another drops the last.
/// </summary>
public sealed class FastBuffer : IDisposable
{
    private const double KeepSeconds = 30 * 60;
    private const long MostBytes = 600L * 1024 * 1024;
    /// <summary>Less than this is not worth having: about a minute and a half of video.</summary>
    private const long LeastBytes = 50L * 1024 * 1024;

    /// <summary>A player goes on re-reading a live playlist while paused, so no requests means no viewer.</summary>
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(75);
    /// <summary>And a pause this long has lost its place anyway.</summary>
    private static readonly TimeSpan PausedGrace = TimeSpan.FromMinutes(45);

    private sealed record Segment(long Sequence, string Uri, double Seconds, bool Discontinuity);
    private sealed record Held(long Number, double Seconds, long Bytes, bool Discontinuity);

    private readonly string _dir;
    private readonly long _mostBytes;
    private readonly HttpClient _http;
    private readonly Func<Task<string>> _resolveUrl;
    private readonly ILogger _log;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Held> _held = [];
    private double _heldSeconds;
    private long _heldBytes;
    private long _next;                 // our own numbering: the CDN's restarts when its session does
    private long _dropped, _droppedDiscontinuities;
    private int _target = 6;
    private string _mediaUrl = "";
    private long _lastSequence = -1;    // the CDN's
    private bool _gap;
    private DateTime _lastAccess = DateTime.UtcNow, _lastSegment = DateTime.UtcNow;
    private Task _loop = Task.CompletedTask;

    public string Id { get; } = Guid.NewGuid().ToString("n")[..12];
    public string ChannelPath { get; }
    public bool Running { get; private set; }

    private FastBuffer(string channelPath, string root, long mostBytes, HttpClient http,
        Func<Task<string>> resolveUrl, ILogger log)
    {
        ChannelPath = channelPath;
        _dir = Path.Combine(root, Id);
        _mostBytes = mostBytes;
        _http = http;
        _resolveUrl = resolveUrl;
        _log = log;
    }

    /// <summary>Clears out what an earlier run of the app left behind.</summary>
    public static void Clear(string root)
    {
        try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        catch { /* the next launch tries again */ }
    }

    /// <summary>Returns once there is enough to start playing. Throws when the channel cannot be buffered.</summary>
    public static async Task<FastBuffer> StartAsync(string channelPath, string root, long freeBytes,
        HttpClient http, Func<Task<string>> resolveUrl, ILogger log)
    {
        var most = Math.Min(MostBytes, freeBytes / 3);
        if (most < LeastBytes) throw new InvalidOperationException("not enough free storage");
        var buffer = new FastBuffer(channelPath, root, most, http, resolveUrl, log);
        try { await buffer.OpenAsync(); }
        catch { buffer.Dispose(); throw; }
        log.LogInformation("Buffering {Path}, up to {Megabytes} MB", channelPath, most / 1024 / 1024);
        return buffer;
    }

    private async Task OpenAsync()
    {
        var ct = _stop.Token;
        Directory.CreateDirectory(_dir);
        _mediaUrl = await PickVariantAsync(await _resolveUrl(), ct);
        var (segments, target, _) = await ReadPlaylistAsync(_mediaUrl, ct);
        if (segments.Count == 0) throw new InvalidOperationException("the channel's playlist is empty");
        _target = target;

        // Join near the live edge, fetched side by side so changing channel stays quick.
        var first = segments.TakeLast(3).ToList();
        var numbers = first.Select(_ => _next++).ToList();
        var sizes = await Task.WhenAll(first.Select((s, i) => FetchAsync(s.Uri, numbers[i], ct)));
        for (var i = 0; i < first.Count; i++) Add(first[i], numbers[i], sizes[i]);
        if (_held.Count == 0) throw new InvalidOperationException("none of the channel's video could be fetched");

        Running = true;
        _loop = Task.Run(FollowAsync);
    }

    private async Task FollowAsync()
    {
        var ct = _stop.Token;
        var failures = 0;
        var newestAt = DateTime.UtcNow;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var now = DateTime.UtcNow;
                if (now - _lastAccess > IdleTimeout || now - _lastSegment > PausedGrace)
                {
                    _log.LogInformation("Stopped buffering {Path}", ChannelPath);
                    break;
                }

                var wait = Math.Clamp(_target / 2.0, 1, 4);
                try
                {
                    // A CDN session can lapse, or its playlist simply stop moving. Ask for a new one.
                    if (failures >= 3 || now - newestAt > TimeSpan.FromSeconds(45))
                    {
                        newestAt = now;
                        failures = 0;
                        _mediaUrl = await PickVariantAsync(await _resolveUrl(), ct);
                        _lastSequence = -1;
                        _gap = true;
                    }

                    var (segments, target, ended) = await ReadPlaylistAsync(_mediaUrl, ct);
                    _target = Math.Max(_target, target);
                    // Numbering that went backwards is a stream that started over.
                    if (segments.Count > 0 && segments[^1].Sequence < _lastSequence - 1) { _lastSequence = -1; _gap = true; }
                    var fresh = _lastSequence < 0
                        ? segments.TakeLast(3).ToList()
                        : segments.Where(s => s.Sequence > _lastSequence).ToList();
                    foreach (var segment in fresh)
                    {
                        if (_lastSequence >= 0 && segment.Sequence != _lastSequence + 1) _gap = true;
                        var number = _next++;
                        Add(segment, number, await FetchAsync(segment.Uri, number, ct));
                        newestAt = DateTime.UtcNow;
                    }
                    failures = ended ? 3 : 0;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested &&
                                           ex is HttpRequestException or IOException or TaskCanceledException)
                {
                    failures++;
                    _log.LogWarning("{Path}: could not follow the channel ({Count}): {Message}", ChannelPath, failures, ex.Message);
                    wait = 2;
                }
                await Task.Delay(TimeSpan.FromSeconds(wait), ct);
            }
        }
        catch (OperationCanceledException) { /* stopped */ }
        catch (Exception ex) { _log.LogWarning(ex, "Buffering {Path} failed", ChannelPath); }
        finally
        {
            Running = false;    // the player gets a 404 and tunes again
            Clear(_dir);
        }
    }

    /// <summary>Bytes saved, or 0 when the segment could not be had.</summary>
    private async Task<long> FetchAsync(string uri, long number, CancellationToken ct)
    {
        var file = FileFor(number);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
                response.EnsureSuccessStatusCode();
                await using var output = File.Create(file);
                await response.Content.CopyToAsync(output, ct);
                return output.Length;
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                try { File.Delete(file); } catch { /* cleared later */ }
                if (attempt == 3) return 0;
                await Task.Delay(TimeSpan.FromSeconds(attempt), ct);
            }
        }
    }

    private void Add(Segment segment, long number, long bytes)
    {
        _lastSequence = segment.Sequence;
        if (bytes == 0) { _gap = true; return; }

        var stale = new List<long>();
        lock (_held)
        {
            // A longer segment than announced must still fit under the declared target duration.
            _target = Math.Max(_target, (int)Math.Round(segment.Seconds, MidpointRounding.AwayFromZero));
            _held.Add(new Held(number, segment.Seconds, bytes, _held.Count > 0 && (segment.Discontinuity || _gap)));
            _heldSeconds += segment.Seconds;
            _heldBytes += bytes;
            while ((_heldSeconds > KeepSeconds || _heldBytes > _mostBytes) && _held.Count > 3)
            {
                var oldest = _held[0];
                _held.RemoveAt(0);
                _dropped++;
                _heldSeconds -= oldest.Seconds;
                _heldBytes -= oldest.Bytes;
                if (oldest.Discontinuity) _droppedDiscontinuities++;
                stale.Add(oldest.Number - 3);   // the player may still be fetching what it just saw listed
            }
        }
        _gap = false;
        foreach (var old in stale)
            try { File.Delete(FileFor(old)); } catch { /* cleared later */ }
    }

    private string FileFor(long number) => Path.Combine(_dir, $"{number}.ts");

    /// <summary>The file behind a name in the playlist, or null when it is no longer kept.</summary>
    public string? FileNamed(string name)
    {
        _lastAccess = _lastSegment = DateTime.UtcNow;
        if (!name.EndsWith(".ts") || !long.TryParse(name[..^3], NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            return null;
        var file = FileFor(number);
        return File.Exists(file) ? file : null;
    }

    public string Playlist()
    {
        _lastAccess = DateTime.UtcNow;
        lock (_held)
        {
            // Our numbers can skip one that could not be fetched, but a playlist counts by position, so
            // the sequence is what has left the front rather than the first file's number.
            var text = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:3\n");
            text.Append("#EXT-X-TARGETDURATION:").Append(_target).Append('\n');
            text.Append("#EXT-X-MEDIA-SEQUENCE:").Append(_dropped).Append('\n');
            text.Append("#EXT-X-DISCONTINUITY-SEQUENCE:").Append(_droppedDiscontinuities).Append('\n');
            foreach (var s in _held)
            {
                if (s.Discontinuity) text.Append("#EXT-X-DISCONTINUITY\n");
                text.Append("#EXTINF:").Append(s.Seconds.ToString("0.000", CultureInfo.InvariantCulture)).Append(",\n");
                text.Append(s.Number).Append(".ts\n");
            }
            return text.ToString();
        }
    }

    // ------------------------------------------------------------------------------ the CDN's playlists

    private async Task<string> PickVariantAsync(string url, CancellationToken ct)
    {
        var (text, baseUri) = await GetTextAsync(url, ct);
        if (!text.Contains("#EXT-X-STREAM-INF")) return baseUri.AbsoluteUri;

        long bestBandwidth = -1;
        string? best = null, info = null;
        foreach (var line in text.Split('\n').Select(l => l.Trim()))
        {
            if (line.StartsWith("#EXT-X-STREAM-INF:")) { info = line; continue; }
            if (info is null || line.Length == 0 || line[0] == '#') continue;
            var match = System.Text.RegularExpressions.Regex.Match(info, @"[:,]BANDWIDTH=(\d+)");
            var bandwidth = match.Success ? long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
            if (bandwidth > bestBandwidth) (bestBandwidth, best) = (bandwidth, new Uri(baseUri, line).AbsoluteUri);
            info = null;
        }
        return best ?? throw new InvalidOperationException("the channel lists no streams");
    }

    private async Task<(List<Segment> Segments, int Target, bool Ended)> ReadPlaylistAsync(string url, CancellationToken ct)
    {
        var (text, baseUri) = await GetTextAsync(url, ct);
        var list = new List<Segment>();
        long sequence = 0;
        double target = 6, duration = 0;
        bool discontinuity = false, ended = false;
        foreach (var line in text.Split('\n').Select(l => l.Trim()))
        {
            if (line.Length == 0) continue;
            if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE:")) long.TryParse(line[22..], out sequence);
            else if (line.StartsWith("#EXT-X-TARGETDURATION:")) target = Number(line[22..]);
            else if (line.StartsWith("#EXTINF:")) duration = Number(line[8..].Split(',')[0]);
            else if (line == "#EXT-X-DISCONTINUITY") discontinuity = true;
            else if (line == "#EXT-X-ENDLIST") ended = true;
            else if (line.StartsWith("#EXT-X-KEY:") && !line.Contains("METHOD=NONE") || line.StartsWith("#EXT-X-MAP:") ||
                     line.StartsWith("#EXT-X-BYTERANGE:"))
                throw new InvalidOperationException("the channel's format cannot be copied");
            else if (line[0] != '#')
            {
                list.Add(new Segment(sequence++, new Uri(baseUri, line).AbsoluteUri, duration, discontinuity));
                discontinuity = false;
            }
        }
        return (list, Math.Max(1, (int)Math.Ceiling(target)), ended);

        static double Number(string s) =>
            double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : 6;
    }

    private async Task<(string Text, Uri BaseUri)> GetTextAsync(string url, CancellationToken ct)
    {
        using var response = await _http.GetAsync(url, ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadAsStringAsync(ct), response.RequestMessage?.RequestUri ?? new Uri(url));
    }

    public void Dispose()
    {
        _stop.Cancel();
        if (_loop.IsCompleted) Clear(_dir);     // otherwise the loop clears up as it ends
    }
}
