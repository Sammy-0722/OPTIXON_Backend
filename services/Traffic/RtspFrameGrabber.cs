using System.Diagnostics;
using OpenCvSharp;

namespace AIManagement.Api.services;

public sealed class StreamUnavailableException : Exception
{
    public StreamUnavailableException(string message) : base(message) { }
}

/// <summary>
/// Reads an RTSP stream (or a camera index, or a file for testing) on its own thread and keeps ONLY the newest
/// frame. A slow consumer therefore skips frames instead of falling behind, and every frame carries the
/// wall-clock time it arrived, which is what speed estimation needs (RTSP's reported fps is unreliable).
/// </summary>
public sealed class RtspFrameGrabber : IDisposable
{
    private readonly VideoCapture _cap;
    private readonly Thread _thread;
    private readonly object _gate = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly bool _isFile;
    private readonly double _fileFps;
    private Mat? _latest;
    private double _latestTs;
    private long _seq;
    private volatile bool _stop;
    private volatile bool _faulted;
    private volatile bool _endOfFile;

    public int Width { get; }
    public int Height { get; }
    /// <summary>True once the stream stopped delivering frames (network drop, camera off, end of file).</summary>
    public bool Faulted => _faulted;
    public bool EndOfFile => _endOfFile;

    public RtspFrameGrabber(string source)
    {
        _isFile = File.Exists(source);
        _cap = int.TryParse(source, out var cam) ? new VideoCapture(cam)
             : _isFile ? new VideoCapture(source)
             : new VideoCapture(source, VideoCaptureAPIs.FFMPEG);
        if (!_cap.IsOpened())
        {
            _cap.Dispose();
            throw new StreamUnavailableException($"Cannot open stream: {Redact(source)}");
        }
        Width = (int)_cap.Get(VideoCaptureProperties.FrameWidth);
        Height = (int)_cap.Get(VideoCaptureProperties.FrameHeight);
        double f = _cap.Get(VideoCaptureProperties.Fps);
        _fileFps = f > 0 && f < 240 ? f : 25;

        _thread = new Thread(Loop) { IsBackground = true, Name = "rtsp-grabber" };
        _thread.Start();
    }

    private void Loop()
    {
        int fails = 0;
        try
        {
            while (!_stop)
            {
                var m = new Mat();
                if (!_cap.Read(m) || m.Empty())
                {
                    m.Dispose();
                    if (_isFile) { _endOfFile = true; _faulted = true; return; }
                    if (++fails >= 30) { _faulted = true; return; }      // about 3 s without a frame
                    Thread.Sleep(100);
                    continue;
                }
                fails = 0;
                double ts = _clock.Elapsed.TotalSeconds;
                lock (_gate)
                {
                    _latest?.Dispose();                                   // the consumer never saw it: drop
                    _latest = m; _latestTs = ts; _seq++;
                }
                if (_isFile) Thread.Sleep((int)(1000 / _fileFps));       // play files at real speed, like a live camera
            }
        }
        catch { _faulted = true; }
        finally { _cap.Dispose(); }                                       // disposed here so Read() can never race with it
    }

    public bool WaitForFirstFrame(TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout && !_faulted)
        {
            lock (_gate) if (_seq > 0) return true;
            Thread.Sleep(20);
        }
        lock (_gate) return _seq > 0;
    }

    /// <summary>Takes the newest frame if it is newer than lastSeq. The CALLER owns (and disposes) the returned Mat.</summary>
    public bool TryTakeLatest(ref long lastSeq, out Mat? frame, out double ts)
    {
        lock (_gate)
        {
            if (_latest is null || _seq == lastSeq) { frame = null; ts = 0; return false; }
            frame = _latest; ts = _latestTs; lastSeq = _seq;
            _latest = null;
            return true;
        }
    }

    internal static string Redact(string s)             // never log camera passwords
    {
        int at = s.IndexOf('@');
        int sch = s.IndexOf("://", StringComparison.Ordinal);
        return at > 0 && sch > 0 && at > sch ? s[..(sch + 3)] + "***@" + s[(at + 1)..] : s;
    }

    public void Dispose()
    {
        _stop = true;
        _thread.Join(TimeSpan.FromSeconds(5));
        lock (_gate) { _latest?.Dispose(); _latest = null; }
    }
}
