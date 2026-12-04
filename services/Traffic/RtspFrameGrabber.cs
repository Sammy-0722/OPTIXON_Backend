using System.Diagnostics;
using OpenCvSharp;

namespace AIManagement.Api.services;

public sealed class StreamUnavailableException : Exception
{
    public StreamUnavailableException(string message) : base(message) { }
}

/// <summary>
/// Reads an RTSP stream (or a camera index, or a video file) on its own thread.
/// Live sources: keeps ONLY the newest frame, stamped with the wall-clock time it arrived.
/// Files: analysed offline. No frame is lost (the reader waits for the analysis), and each frame is stamped with
/// its position in the video, so speeds are right however slowly the analysis runs.
/// </summary>
public sealed class RtspFrameGrabber : IDisposable
{
    private readonly VideoCapture _cap;
    private readonly Thread _thread;
    private readonly object _gate = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly bool _isFile;
    private readonly double _fileFps;
    private readonly int _fileStep;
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
    public bool IsFile => _isFile;
    /// <summary>Frames per second of VIDEO time that reach the analysis (files only).</summary>
    public double EffectiveFps => _fileFps / _fileStep;

    public RtspFrameGrabber(string source, double targetFps = 0)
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
        _fileStep = _isFile && targetFps > 0 ? Math.Max(1, (int)Math.Round(_fileFps / targetFps)) : 1;

        _thread = new Thread(Loop) { IsBackground = true, Name = "rtsp-grabber" };
        _thread.Start();
    }

    private void Loop()
    {
        int fails = 0;
        long readIdx = 0;          // video frames read so far (files): each frame's position in video time
        try
        {
            while (!_stop)
            {
                if (_isFile)
                {
                    // wait until the analysis has taken the previous frame, so no frame is ever dropped
                    while (!_stop)
                    {
                        lock (_gate) { if (_latest is null) break; }
                        Thread.Sleep(1);
                    }
                    if (_stop) break;
                    for (int k = 1; k < _fileStep; k++)         // skip frames cheaply to match the analysis rate
                    {
                        if (!_cap.Grab()) break;
                        readIdx++;
                    }
                }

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
                double ts = _isFile ? readIdx / _fileFps : _clock.Elapsed.TotalSeconds;
                readIdx++;
                lock (_gate)
                {
                    _latest?.Dispose();                                   // live only: the consumer never saw it
                    _latest = m; _latestTs = ts; _seq++;
                }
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