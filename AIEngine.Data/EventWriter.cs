using System.Text;
using System.Threading.Channels;
using AIEngine.Core;

namespace AIEngine.Data;

public sealed class EventWriter : IEventSink, IAsyncDisposable
{
    readonly Channel<(string Raw, int Bytes)> queue;
    readonly int byteLimit;
    readonly Task pump;
    int pending, dropped;
    public int Dropped => Volatile.Read(ref dropped);
    public bool Healthy => !pump.IsFaulted && Dropped == 0;
    public string Segment { get; }

    public EventWriter(string directory, int capacity = 4096, int bytes = 16 * 1024 * 1024)
    {
        Directory.CreateDirectory(directory);
        Segment = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".jsonl");
        byteLimit = bytes;
        queue = Channel.CreateBounded<(string, int)>(new BoundedChannelOptions(capacity) { SingleReader = true });
        pump = Task.Run(WriteLoop);
    }
    public bool TryAppend(string validatedEnvelopeJson)
    {
        var n = Encoding.UTF8.GetByteCount(validatedEnvelopeJson);
        if (n <= Wire.MaxBytes && !validatedEnvelopeJson.Contains('\n') && !validatedEnvelopeJson.Contains('\r') && !pump.IsFaulted)
        {
            var size = Interlocked.Add(ref pending, n);
            if (size <= byteLimit && queue.Writer.TryWrite((validatedEnvelopeJson, n))) return true;
            Interlocked.Add(ref pending, -n);
        }
        Interlocked.Increment(ref dropped);
        return false;
    }
    async Task WriteLoop()
    {
        var open = Path.ChangeExtension(Segment, ".open");
        await using (var writer = new StreamWriter(new FileStream(open, FileMode.CreateNew, FileAccess.Write, FileShare.Read),
            new UTF8Encoding(false))
        { NewLine = "\n" })
        {
            while (await queue.Reader.WaitToReadAsync())
            {
                for (int i = 0; i < 128 && queue.Reader.TryRead(out var item); i++)
                {
                    await writer.WriteLineAsync(item.Raw);
                    Interlocked.Add(ref pending, -item.Bytes);
                }
                await writer.FlushAsync();
            }
        }
        File.Move(open, Segment);
    }
    public async ValueTask DisposeAsync()
    {
        queue.Writer.TryComplete();
        await pump;
    }
}
