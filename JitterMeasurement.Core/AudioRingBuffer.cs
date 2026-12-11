namespace JitterMeasurement.Core;

public sealed class AudioRingBuffer
{
    private float[] _buffer;
    private readonly object _lock = new();
    private int _writeIndex;
    private int _count;

    public AudioRingBuffer(int capacity)
    {
        if (capacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity));
        }

        _buffer = new float[capacity];
    }

    public int Capacity
    {
        get
        {
            lock (_lock)
            {
                return _buffer.Length;
            }
        }
    }

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _count;
            }
        }
    }

    public void Write(ReadOnlySpan<float> samples)
    {
        lock (_lock)
        {
            var capacity = _buffer.Length;
            foreach (var sample in samples)
            {
                _buffer[_writeIndex] = sample;
                _writeIndex = (_writeIndex + 1) % capacity;
                if (_count < capacity)
                {
                    _count++;
                }
            }
        }
    }

    public float[] CopyLatest(int sampleCount)
    {
        if (sampleCount <= 0)
        {
            return Array.Empty<float>();
        }

        lock (_lock)
        {
            var capacity = _buffer.Length;
            var count = Math.Min(sampleCount, _count);
            var result = new float[count];
            var start = (_writeIndex - count + capacity) % capacity;

            if (start + count <= capacity)
            {
                Array.Copy(_buffer, start, result, 0, count);
            }
            else
            {
                var firstPart = capacity - start;
                Array.Copy(_buffer, start, result, 0, firstPart);
                Array.Copy(_buffer, 0, result, firstPart, count - firstPart);
            }

            return result;
        }
    }

    public void Resize(int newCapacity)
    {
        if (newCapacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(newCapacity));
        }

        lock (_lock)
        {
            if (newCapacity == _buffer.Length)
            {
                _writeIndex = 0;
                _count = 0;
                Array.Clear(_buffer);
                return;
            }

            _buffer = new float[newCapacity];
            _writeIndex = 0;
            _count = 0;
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _writeIndex = 0;
            _count = 0;
            Array.Clear(_buffer);
        }
    }
}
