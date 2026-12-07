namespace Atlas.Infrastructure.Inpi.IntegrationTests;

/// <summary>
/// Corps de réponse simulé, segment par segment : chaque segment arrive après son délai (annulable), puis le flux se
/// termine — ou se tait jusqu'à l'annulation (<c>stallWhenExhausted</c>), comme un INPI qui cale après ses en-têtes —,
/// ou lève l'exception de transport donnée (<c>failWhenExhausted</c>).
/// </summary>
internal sealed class ScriptedBodyStream(
    IEnumerable<(TimeSpan Delay, byte[] Data)> segments,
    bool stallWhenExhausted = false,
    Exception? failWhenExhausted = null) : Stream
{
    private readonly Queue<(TimeSpan Delay, byte[] Data)> _segments = new(segments);
    private ReadOnlyMemory<byte> _pending;

    public int ReadCalls { get; private set; }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <summary>Corps livré d'un coup, sans délai.</summary>
    public static ScriptedBodyStream Immediate(byte[] data) => new([(TimeSpan.Zero, data)]);

    /// <summary>Corps égrené : <paramref name="count"/> segments de <paramref name="chunk"/>, chacun après <paramref name="delay"/>.</summary>
    public static ScriptedBodyStream Trickling(byte[] chunk, TimeSpan delay, int count) =>
        new(Enumerable.Repeat((delay, chunk), count));

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ReadCalls++;
        if (_pending.IsEmpty)
        {
            if (!_segments.TryDequeue(out (TimeSpan Delay, byte[] Data) segment))
            {
                if (failWhenExhausted is not null)
                {
                    throw failWhenExhausted;
                }

                if (stallWhenExhausted)
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }

                return 0;
            }

            if (segment.Delay > TimeSpan.Zero)
            {
                await Task.Delay(segment.Delay, cancellationToken);
            }

            _pending = segment.Data;
        }

        int count = Math.Min(buffer.Length, _pending.Length);
        _pending[..count].CopyTo(buffer);
        _pending = _pending[count..];
        return count;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
