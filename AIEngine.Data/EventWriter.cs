using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using AIEngine.Core;

namespace AIEngine.Data;

public sealed class EventWriter : IEventSink, IAsyncDisposable
{
    // Reserve a bounded, independent loss ledger so a full data queue can report its own gaps.
    sealed record Gap(JsonObject Header, long First, long Last, string Scope);
    readonly object sync = new();
    readonly List<Gap> gaps = [];
    bool closed;
    int unrecorded;
    public int UnrecordedDrops => Volatile.Read(ref unrecorded);
    readonly Channel<(string Raw, int Bytes, Gap[] Before)> queue;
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
        queue = Channel.CreateBounded<(string, int, Gap[])>(new BoundedChannelOptions(capacity) { SingleReader = true });
        pump = Task.Run(WriteLoop);
    }
    public bool TryAppend(string validatedEnvelopeJson)
    {
        var n = Encoding.UTF8.GetByteCount(validatedEnvelopeJson);
        lock (sync)
        {
            if (closed || pump.IsFaulted || n > Wire.MaxBytes || validatedEnvelopeJson.Contains('\n') || validatedEnvelopeJson.Contains('\r'))
            {
                Interlocked.Increment(ref dropped);
                Interlocked.Increment(ref unrecorded);
                return false;
            }
            var size = Interlocked.Add(ref pending, n);
            if (size <= byteLimit && queue.Writer.TryWrite((validatedEnvelopeJson, n, gaps.ToArray())))
            {
                gaps.Clear();
                return true;
            }
            Interlocked.Add(ref pending, -n);
            Interlocked.Increment(ref dropped);
            try
            {
                var raw = Wire.Parse(validatedEnvelopeJson);
                var seq = raw.GetProperty("seq").GetInt64();
                var scope = JsonSerializer.Serialize(new[]{raw.S("project"),raw.S("instance"),raw.S("session"),raw.S("episode"),
                    raw.S("stream"),raw.S("clock"),raw.S("manifest"),raw.S("profile")});
                if (gaps.Count > 0 && gaps[^1].Scope == scope && gaps[^1].Last + 1 == seq)
                    gaps[^1] = gaps[^1] with { Last = seq };
                else if (gaps.Count < 32)
                {
                    var header = JsonNode.Parse(validatedEnvelopeJson)!.AsObject();
                    header.Remove("payload");
                    header["event"] = "Gap";
                    header["eid"] = Guid.NewGuid().ToString("N");
                    gaps.Add(new(header, seq, seq, scope));
                }
                else Interlocked.Increment(ref unrecorded);
            }
            catch (Exception e) when (e is JsonException or InvalidDataException or KeyNotFoundException or InvalidOperationException or FormatException)
            { Interlocked.Increment(ref unrecorded); }
            return false;
        }
    }
    static async Task WriteGaps(StreamWriter output, Gap[] lost)
    {
        foreach (var gap in lost)
        {
            gap.Header["payload"] = JsonSerializer.SerializeToNode(new { first = gap.First, last = gap.Last, reason = "queue-overflow" });
            await output.WriteLineAsync(gap.Header.ToJsonString());
        }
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
                    if (item.Before.Length != 0) await WriteGaps(writer, item.Before);
                    await writer.WriteLineAsync(item.Raw);
                    Interlocked.Add(ref pending, -item.Bytes);
                }
                await writer.FlushAsync();
            }
            Gap[] tail;
            lock (sync) tail = gaps.ToArray();
            await WriteGaps(writer, tail);
        }
        File.Move(open, Segment);
    }
    public async ValueTask DisposeAsync()
    {
        lock (sync) { closed = true; queue.Writer.TryComplete(); }
        await pump;
    }
}
