namespace Firefly.GameCaptureProbe.Core;

public sealed class TemporalFrameBuffer
{
    private readonly int _capacity;
    private readonly object _gate = new();
    private readonly Queue<TemporalFrame> _frames = new();

    public TemporalFrameBuffer(int capacity = 4)
    {
        if (capacity < 2)
            throw new ArgumentOutOfRangeException(nameof(capacity));
        _capacity = capacity;
    }

    public void Add(TemporalFrame frame)
    {
        lock (_gate)
        {
            _frames.Enqueue(frame);
            while (_frames.Count > _capacity)
                _frames.Dequeue();
        }
    }

    public IReadOnlyList<TemporalFrame> Snapshot()
    {
        lock (_gate)
            return _frames.ToArray();
    }

    public void Clear()
    {
        lock (_gate)
            _frames.Clear();
    }
}
