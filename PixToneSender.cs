using System.Diagnostics;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Channels;

namespace PixTone;

/// <summary>Changes 48 kHz stereo s16le in place, right before it is sent.</summary>
public delegate void PcmFilter(Span<byte> pcm);

/// <summary>
///     Sends PixTone datagrams to one board. The caller feeds 48 kHz stereo s16le.
///     Packet n is due at the first send plus n × 7.5 ms. A late wakeup does not move
///     that schedule, so the average rate stays 48 kHz instead of slowing down.
/// </summary>
public sealed class PixToneSender : IDisposable
{
    private readonly UdpClient _udp = new();
    private System.Net.IPEndPoint[] _targets;
    private (System.Net.IPEndPoint Ep, int Delay)[] _redundant = [];

    /// <summary>The second copy's default distance when the board gives none: 45 ms (6 packets).</summary>
    public const int RedundancyDefaultMs = 45;

    /// <summary>The longest distance a copy can have: the history holds 32 packets (240 ms).</summary>
    public const int RedundancyMaxMs = 225;

    private readonly (uint Seq, byte[] Data)?[] _history = new (uint, byte[])?[32];
    private readonly object _gate = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly object _clockGate = new();
    private TimeSpan _skipped;
    private TimeSpan? _heldAt;

    public void PauseClock()
    {
        lock (_clockGate)
        {
            if (_heldAt == null) _heldAt = _clock.Elapsed;
        }
    }

    public void ResumeClock()
    {
        lock (_clockGate)
        {
            if (_heldAt == null) return;
            _skipped += _clock.Elapsed - _heldAt.Value;
            _heldAt = null;
        }
    }

    private TimeSpan MediaNow
    {
        get
        {
            lock (_clockGate)
            {
                var now = _heldAt ?? _clock.Elapsed;
                return now - _skipped;
            }
        }
    }

    private bool IsHeld
    {
        get { lock (_clockGate) return _heldAt != null; }
    }

    public bool IsPaused => IsHeld;

    /// <summary>
    ///     Gets every packet when it is due, so what it mixes in is heard at once and not after the 4 s
    ///     <see cref="PumpAsync" /> has in hand. It must be quick and not throw.
    /// </summary>
    public PcmFilter? Filter { get; set; }

    private uint _seq;
    private uint _sampleIndex;
    private bool _discontinuity = true;
    private TimeSpan? _origin;
    private int _sent;

    public PixToneSender(string host, int port = PixToneProtocol.Port)
    {
        _targets = [PixToneProtocol.Endpoint(host, port)];
    }

    /// <summary>
    ///     Another board that gets every datagram as well, on the same schedule and with the same sequence
    ///     numbers: several panels playing one stream. Answers (keys, spectrum) come from all of them.
    /// </summary>
    public void AddMirror(string host, int port = PixToneProtocol.Port)
    {
        var ep = PixToneProtocol.Endpoint(host, port);
        lock (_gate)
        {
            if (!_targets.Contains(ep)) _targets = [.. _targets, ep];
        }
    }

    /// <summary>
    ///     Changes the boards while a stream runs. One that joins starts in the middle of it, one that is not in the
    ///     list gets nothing from now on. With an empty list the schedule goes on and nobody hears it.
    /// </summary>
    public void SetTargets(IEnumerable<string> hosts, int port = PixToneProtocol.Port)
    {
        var targets = hosts.Select(h => PixToneProtocol.Endpoint(h, port)).Distinct().ToArray();
        lock (_gate)
        {
            _targets = targets;
            _redundant = [.. _redundant.Where(r => targets.Contains(r.Ep))];
        }
    }

    /// <summary>
    ///     This board (the main one or a mirror) also gets every audio packet a second time,
    ///     <paramref name="delayMs" /> later (rounded to whole 7.5 ms packets, 7.5 to 225 ms), without the
    ///     discontinuity flag. A board that places packets by their sample index fills a gap Wi-Fi left with
    ///     the copy before it plays it; a longer distance also covers longer radio pauses, as long as it stays
    ///     well inside the board's jitter cushion. Costs one more stream (about 1.5 Mbit/s) to that board only.
    /// </summary>
    public void SetRedundant(string host, int delayMs = RedundancyDefaultMs, int port = PixToneProtocol.Port)
    {
        var ep = PixToneProtocol.Endpoint(host, port);
        var delay = Math.Clamp((int)Math.Round(delayMs / PixToneProtocol.PacketMs), 1, _history.Length - 2);
        lock (_gate)
            _redundant = [.. _redundant.Where(r => !r.Ep.Equals(ep)), (ep, delay)];
    }

    public void SetVolume(int volumePercent, bool mute) => Send(PixToneProtocol.VolumePacket(volumePercent, mute));

    public void SetTitle(string? title) => Send(PixToneProtocol.TitlePacket(title));

    public void SendControl(byte[] datagram) => Send(datagram);

    /// <summary>
    ///     Waits for a datagram from the board (for example <c>VKEY</c>). Call it only after a
    ///     first send, which binds the local port; the board answers to that port.
    /// </summary>
    public async Task<byte[]> ReceiveAsync(CancellationToken ct = default)
    {
        var r = await _udp.ReceiveAsync(ct).ConfigureAwait(false);
        return r.Buffer;
    }

    /// <summary>How far ahead <see cref="PumpAsync" /> reads its source: 4 s.</summary>
    public const int ReadAheadPackets = (int)(4000 / PixToneProtocol.PacketMs);

    /// <summary>
    ///     Sends a PCM stream on the 48 kHz schedule. A reader task keeps up to 4 s of the source in hand:
    ///     network sources (YouTube through FFmpeg) arrive in bursts, and reading only as fast as sending left
    ///     the pipe (about 340 ms) as the only reserve. A longer stall then stopped the stream and the catch-up
    ///     came as one burst, which the boards heard as dropouts.
    /// </summary>
    public async Task PumpAsync(Stream pcm, CancellationToken ct = default, Action? onFirstPacket = null)
    {
        var ahead = Channel.CreateBounded<(byte[] Data, int Length)>(new BoundedChannelOptions(ReadAheadPackets)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait
        });
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var reader = Task.Run(async () =>
        {
            try
            {
                while (!readCts.IsCancellationRequested)
                {
                    var buf = new byte[PixToneProtocol.PcmBytes];
                    var n = 0;
                    while (n < buf.Length)
                    {
                        var read = await pcm.ReadAsync(buf.AsMemory(n, buf.Length - n), readCts.Token).ConfigureAwait(false);
                        if (read == 0) break;
                        n += read;
                    }
                    if (n >= 8) await ahead.Writer.WriteAsync((buf, n & ~3), readCts.Token).ConfigureAwait(false);
                    if (n < buf.Length) break; // end of the source
                }
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            finally
            {
                ahead.Writer.TryComplete();
            }
        }, readCts.Token);

        try
        {
            TimeSpan? origin = null;
            var sent = 0;
            while (!ct.IsCancellationRequested)
            {
                if (!ahead.Reader.TryRead(out var packet))
                {
                    if (!await ahead.Reader.WaitToReadAsync(ct).ConfigureAwait(false)) return; // source ended
                    continue;
                }

                if (origin == null)
                {
                    SendPcm(packet.Data.AsSpan(0, packet.Length));
                    origin = MediaNow;
                    onFirstPacket?.Invoke();
                    sent = 1;
                    continue;
                }

                var due = origin.Value + TimeSpan.FromMilliseconds(sent * PixToneProtocol.PacketMs);
                if (MediaNow < due)
                    await WaitUntil(due, ct).ConfigureAwait(false);
                while (IsHeld)
                    await Task.Delay(20, ct).ConfigureAwait(false);
                SendPcm(packet.Data.AsSpan(0, packet.Length));
                sent++;
            }
        }
        finally
        {
            readCts.Cancel();
            try { await reader.ConfigureAwait(false); } catch { /* ended */ }
        }
    }

    /// <summary>Send one PCM packet on the shared 48 kHz schedule. Blocks until it is due.</summary>
    public void Submit(byte[] pcm)
    {
        while (IsHeld) Thread.Sleep(20);
        if (_origin == null)
        {
            SendPcm(pcm);
            _origin = MediaNow;
            _sent = 1;
            return;
        }

        var due = _origin.Value + TimeSpan.FromMilliseconds(_sent * PixToneProtocol.PacketMs);
        while (MediaNow < due)
        {
            if (IsHeld) { Thread.Sleep(20); continue; }
            var left = due - MediaNow;
            if (PreciseSleep.Available) PreciseSleep.Sleep(left);
            else if (left > TimeSpan.FromMilliseconds(2)) Thread.Sleep(1);
            else Thread.SpinWait(40);
        }
        SendPcm(pcm);
        _sent++;
    }

    public void Dispose() => _udp.Dispose();

    private async Task WaitUntil(TimeSpan due, CancellationToken ct)
    {
        while (MediaNow < due)
        {
            ct.ThrowIfCancellationRequested();
            if (IsHeld)
            {
                await Task.Delay(20, ct).ConfigureAwait(false);
                continue;
            }
            var left = due - MediaNow;
            if (PreciseSleep.Available)
            {
                // A packet is 7.5 ms. Spinning the last 12 ms before each one kept a pool thread busy all the
                // time. Linux: sleep exactly instead (at most one packet, ~7.5 ms; longer waits in steps so a
                // cancel or hold is seen). Task.Delay is no option: it often woke 15-20 ms late and the
                // packets went out in clumps.
                PreciseSleep.Sleep(left < TimeSpan.FromMilliseconds(20) ? left : TimeSpan.FromMilliseconds(20));
            }
            else if (left > TimeSpan.FromMilliseconds(12))
                await Task.Delay(8, ct).ConfigureAwait(false);
            else
                Thread.SpinWait(40);
        }
    }

    private void SendPcm(Span<byte> pcm)
    {
        Filter?.Invoke(pcm);
        var flags = _discontinuity ? PixToneProtocol.FlagDiscontinuity : (ushort)0;
        _discontinuity = false;
        var frames = (uint)(pcm.Length / 4);
        var seq = _seq++;
        var packet = PixToneProtocol.AudioPacket(seq, _sampleIndex, flags, pcm);
        Send(packet);
        _sampleIndex += frames;
        if (_redundant.Length == 0) return;
        // A new stream: copies of the old one must not follow it.
        if (flags != 0) Array.Clear(_history);
        var copy = (byte[])packet.Clone();
        copy[12] = 0;   // flags off: a late copy must not restart the stream on the board
        copy[13] = 0;
        _history[seq % (uint)_history.Length] = (seq, copy);
        lock (_gate)
            foreach (var (ep, delay) in _redundant)
            {
                var old = _history[(seq - (uint)delay) % (uint)_history.Length];
                if (old is { } o && o.Seq == seq - (uint)delay) _udp.Send(o.Data, o.Data.Length, ep);
            }
    }

    private void Send(byte[] datagram)
    {
        lock (_gate)
        {
            foreach (var target in _targets)
                _udp.Send(datagram, datagram.Length, target);
        }
    }
}
