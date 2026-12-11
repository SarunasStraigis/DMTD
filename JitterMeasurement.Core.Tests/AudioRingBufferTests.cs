using JitterMeasurement.Core;
using Xunit;

namespace JitterMeasurement.Core.Tests;

public sealed class AudioRingBufferTests
{
    [Fact]
    public void Resize_ExpandsCapacityAndAllowsLargerWindow()
    {
        var buffer = new AudioRingBuffer(16);
        buffer.Write(Enumerable.Range(0, 16).Select(i => (float)i).ToArray());
        Assert.Equal(16, buffer.Capacity);
        Assert.Equal(16, buffer.Count);

        buffer.Resize(64);
        Assert.Equal(64, buffer.Capacity);
        Assert.Equal(0, buffer.Count);

        var samples = Enumerable.Range(1, 50).Select(i => (float)i).ToArray();
        buffer.Write(samples);

        Assert.Equal(50, buffer.Count);
        var copied = buffer.CopyLatest(50);
        Assert.Equal(samples, copied);
    }

    [Fact]
    public void Resize_WithSameCapacityClearsExistingSamples()
    {
        var buffer = new AudioRingBuffer(16);
        buffer.Write(new float[] { 1, 2, 3, 4 });
        Assert.Equal(4, buffer.Count);

        buffer.Resize(16);

        Assert.Equal(16, buffer.Capacity);
        Assert.Equal(0, buffer.Count);
        Assert.Empty(buffer.CopyLatest(4));
    }

    [Fact]
    public void Resize_ThrowsForNonPositiveCapacity()
    {
        var buffer = new AudioRingBuffer(16);
        Assert.Throws<ArgumentOutOfRangeException>(() => buffer.Resize(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => buffer.Resize(-5));
    }
}
