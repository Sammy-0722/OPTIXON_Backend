using System.Text.Json;
using System.Threading.Channels;
using OpenCvSharp;

namespace AIManagement.Api.services;

/// <summary>One line per analysed frame in the overlay data file.</summary>
public sealed class StoredFrame
{
    public double T { get; set; }
    public OverlayFrame? O { get; set; }
}

/// <summary>Saves clean frames plus what was drawn on each, off the analysis thread.</summary>
public sealed class TrafficRawCapture : IDisposable
{
    public static readonly JsonSerializerOptions Json = new() { IncludeFields = true };

    private readonly VideoWriter _video;
    private readonly StreamWriter _data;
    private readonly Channel<(Mat Frame, double Ts, OverlayFrame Overlay)> _queue =
        Channel.CreateBounded<(Mat Frame, double Ts, OverlayFrame Overlay)>(
            new BoundedChannelOptions(30) { SingleReader = true, SingleWriter = true });
    private readonly Task _worker;
    private volatile bool _faulted;

    public bool Faulted => _faulted;
    public int Dropped { get; private set; }

    public TrafficRawCapture(string videoPath, string dataPath, Size size, double fps)
    {
        _video = new VideoWriter(videoPath, FourCC.MJPG, fps, size);
        if (!_video.IsOpened())
        {
            _video.Dispose();
            throw new InvalidOperationException($"Could not create {videoPath}");
        }
        _data = new StreamWriter(dataPath, append: false);
        _worker = Task.Run(WorkAsync);
    }

    /// <summary>Takes ownership of <paramref name="ownedFrame"/>: it is disposed here, whatever happens.</summary>
    public void Enqueue(Mat ownedFrame, double ts, OverlayFrame overlay)
    {
        if (_faulted || !_queue.Writer.TryWrite((ownedFrame, ts, overlay)))
        {
            ownedFrame.Dispose();     // queue full: skip this frame, the analysis must not wait
            Dropped++;
        }
    }

    private async Task WorkAsync()
    {
        await foreach (var (frame, ts, overlay) in _queue.Reader.ReadAllAsync())
        {
            try
            {
                if (!_faulted)
                {
                    string line = JsonSerializer.Serialize(new StoredFrame { T = ts, O = overlay }, Json);
                    _video.Write(frame);
                    _data.WriteLine(line);
                }
            }
            catch { _faulted = true; }
            finally { frame.Dispose(); }
        }
    }

    public void Dispose()
    {
        _queue.Writer.TryComplete();
        try { _worker.Wait(TimeSpan.FromSeconds(60)); } catch { /* shutting down */ }
        _video.Dispose();
        _data.Dispose();
    }
}