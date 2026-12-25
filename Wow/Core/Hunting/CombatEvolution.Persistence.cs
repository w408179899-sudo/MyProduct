using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace Wow.Core.Hunting;

internal sealed partial class CombatEvolution
{
    // Only compact aggregate statistics cross a restart. Pending input and live battle keys do not.
    // A fixed field order keeps saves independent of type/member renaming in the packaged client.
    private const int DigestSize = 32, MaxPayload = 1024 * 1024;
    private const string CompactFormat = Version + "/2", DiscoveryFormat = Version + "/3";
    // The role's JSON envelope Base64 encodes the policy before the database compresses
    // the entire checkpoint. Keep large policy blobs small even during this first step.
    private const byte Packed = 0xCB;
    private const int PackThreshold = 30 * 1024, HeaderSize = 5;

    internal byte[] Save()
    {
        // This runs at battle closure. Avoid successively doubling a MemoryStream into the
        // large-object heap, especially when several workers finish at the same time.
        int capacity = 128;
        foreach (var cohort in _cohorts.Values)
            capacity += 32 + Encoding.UTF8.GetByteCount(cohort.Key) + cohort.Arms.Length * 100;
        var buffer = ArrayPool<byte>.Shared.Rent(capacity);
        try
        {
            using var stream = new MemoryStream(buffer, 0, buffer.Length, writable: true, publiclyVisible: true);
            stream.SetLength(0);
            WriteTo(stream);
            var size = (int)stream.Length;
            if (size <= PackThreshold) return stream.ToArray();
            var packed = ArrayPool<byte>.Shared.Rent(size);
            try
            {
                if (!BrotliEncoder.TryCompress(buffer.AsSpan(0, size), packed.AsSpan(HeaderSize, size - HeaderSize),
                        out var length, quality: 1, window: 18)) return stream.ToArray();
                packed[0] = Packed;
                BinaryPrimitives.WriteInt32LittleEndian(packed.AsSpan(1), size);
                return packed.AsSpan(0, length + HeaderSize).ToArray();
            }
            finally { ArrayPool<byte>.Shared.Return(packed); }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private void WriteTo(MemoryStream stream)
    {
        using var output = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        var guided = _cohorts.Values.Any(cell=>cell.GuidedComparison);
        output.Write(guided ? DiscoveryFormat : CompactFormat);
        output.Write(_randomState);
        output.Write(Frozen);
        output.Write(Revision);
        output.Write(Promotions);
        output.Write(Rollbacks);
        output.Write(Samples);
        output.Write(Trials);
        output.Write(Adverse);
        output.Write(_cohorts.Count);
        foreach (var cohort in _cohorts.Values)
        {
            output.Write(cohort.Key);
            output.Write(cohort.Epoch);
            output.Write(cohort.LastUse);
            output.Write(cohort.Active);
            output.Write(cohort.Previous);
            output.Write((byte)cohort.Credits);
            if(guided) output.Write(cohort.GuidedComparison);
            foreach (var arm in cohort.Arms)
            {
                Write(arm.Time);
                Write(arm.Loss);
                Write(arm.TestTime);
                Write(arm.TestLoss);
                output.Write7BitEncodedInt(arm.Risks);
                output.Write((byte)arm.Slow);
                output.Write((byte)arm.Failures);
                output.Write(arm.Quarantined);
            }
        }
        output.Flush();
        Span<byte> digest = stackalloc byte[DigestSize];
        SHA256.HashData(stream.GetBuffer().AsSpan(0, (int)stream.Length), digest);
        output.Write(digest);
        void Write(Estimate estimate)
        {
            output.Write7BitEncodedInt(estimate.Count);
            if (estimate.Count == 0) return;
            output.Write(estimate.Mean);
            if (estimate.Count > 1) output.Write(estimate.M2);
        }
    }

    internal static CombatEvolution Restore(byte[]? bytes)
    {
        if (bytes is null) return new();
        if (bytes.Length is <= DigestSize or > MaxPayload) return Invalid();
        if (bytes[0] != Packed) return ReadSignedPayload(bytes, bytes.Length);
        var size = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(1));
        if (size is <= PackThreshold or > MaxPayload || size < bytes.Length) return Invalid();
        var buffer = ArrayPool<byte>.Shared.Rent(size);
        try
        {
            using var decoder = new BrotliDecoder();
            var compressed = bytes.AsSpan(HeaderSize);
            if (decoder.Decompress(compressed, buffer.AsSpan(0, size), out var used, out var written) != OperationStatus.Done ||
                used != compressed.Length || written != size) return Invalid();
            return ReadSignedPayload(buffer, size);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static CombatEvolution ReadSignedPayload(byte[] bytes, int length)
    {
        var payload = length - DigestSize;
        if (!SHA256.HashData(bytes.AsSpan(0, payload)).AsSpan().SequenceEqual(bytes.AsSpan(payload, DigestSize))) return Invalid();
        // Keep the profile key and its independent statistics across the compact-save migration.
        // A short-lived preview also used the original marker with compact rows.
        var result = Decode(bytes, payload, legacy: false);
        return result.LoadFailed && bytes[0] == Version.Length ? Decode(bytes, payload, legacy: true) : result;
    }

    private static CombatEvolution Invalid() => new() { LoadFailed = true };

    private static CombatEvolution Decode(byte[] bytes, int payload, bool legacy)
    {
        try
        {
            using var stream = new MemoryStream(bytes, 0, payload, writable: false);
            using var input = new BinaryReader(stream, new UTF8Encoding(false, true));
            var format = input.ReadString();
            if (format != Version && (legacy || format != CompactFormat && format != DiscoveryFormat)) return Invalid();
            var learner = new CombatEvolution
            {
                _randomState = input.ReadUInt32(), Frozen = input.ReadBoolean(),
                Revision = input.ReadInt32(), Promotions = input.ReadInt32(), Rollbacks = input.ReadInt32(),
                Samples = input.ReadInt64(), Trials = input.ReadInt64(), Adverse = input.ReadInt64()
            };
            int count = input.ReadInt32();
            if (count is < 0 or > MaxContexts || learner._randomState == 0 ||
                learner.Revision is < 0 or > 1_000_000_000 || learner.Promotions < 0 || learner.Rollbacks < 0 ||
                (long)learner.Promotions + learner.Rollbacks > learner.Revision ||
                learner.Samples is < 0 or > 1_000_000_000_000 || learner.Trials < 0 ||
                learner.Trials > learner.Samples || learner.Adverse is < 0 or > 1_000_000_000_000)
                return Invalid();
            for (var i = 0; i < count; ++i)
            {
                string key = input.ReadString();
                var fields = key.Split('\u001f');
                int arms = fields.Length - 2;
                if (arms is < 2 or > MaxActions || !Supported(fields[0]) || !Label(fields[1], 256))
                    return Invalid();
                for (var j = 2; j < fields.Length; j++)
                    if (!Label(fields[j], 64) || j > 2 && fields[j] == fields[2] ||
                        j > 3 && string.CompareOrdinal(fields[j - 1], fields[j]) >= 0) return Invalid();
                var cell = new Cohort(key, arms)
                {
                    Epoch = input.ReadInt32(), LastUse = input.ReadInt64(),
                    Active = input.ReadInt32(), Previous = input.ReadInt32(), Credits = legacy ? 0 : input.ReadByte(),
                    GuidedComparison = format==DiscoveryFormat && input.ReadBoolean()
                };
                if (!learner._cohorts.TryAdd(key, cell) || cell.Epoch < 0 || cell.Epoch > learner.Revision ||
                    cell.LastUse < 0 || cell.LastUse > learner.Samples ||
                    cell.Active < 0 || cell.Previous < 0 || cell.Active >= arms || cell.Previous >= arms ||
                    cell.Credits > TrialCost || cell.GuidedComparison && (cell.Pool==null || cell.Active!=0))
                    return Invalid();
                foreach (var arm in cell.Arms)
                {
                    arm.Time = Read(MaxCostMs);
                    arm.Loss = Read(1);
                    arm.TestTime = Read(MaxCostMs);
                    arm.TestLoss = Read(1);
                    arm.Risks = legacy ? input.ReadInt32() : input.Read7BitEncodedInt();
                    arm.Slow = legacy ? input.ReadInt32() : input.ReadByte();
                    arm.Failures = legacy ? 0 : input.ReadByte();
                    arm.Quarantined = input.ReadBoolean();
                    if (arm.Slow is < 0 or > 2 || arm.Failures > 2 || arm.Risks < 0 || arm.Risks > learner.Adverse ||
                        arm.Loss.Count > arm.Time.Count || arm.TestTime.Count > arm.Time.Count ||
                        arm.TestLoss.Count > arm.Loss.Count || arm.TestLoss.Count > arm.TestTime.Count)
                        return Invalid();
                }
                // Early discovery saves counted missing baselines as zero duration.
                // Discard only those spurious streaks, never lift a quarantine.
                if (cell.GuidedComparison && cell.Arms[0].Time.Count == 0)
                    cell.Arms[1].Slow = 0;
                if (cell.Active != 0 && (cell.Arms[cell.Active].Quarantined || cell.Arms[0].Quarantined ||
                    cell.Arms[cell.Active].Time.Count < MinPerArm || cell.Arms[0].Time.Count < Warmup ||
                    cell.Active == cell.Previous || learner.Promotions == 0))
                    return Invalid();
            }
            return stream.Position == stream.Length ? learner : Invalid();

            Estimate Read(double maximum)
            {
                var s = new Estimate { Count = legacy ? input.ReadInt32() : input.Read7BitEncodedInt() };
                if (s.Count == 0 && !legacy) return default;
                s.Mean = input.ReadDouble();
                s.M2 = legacy || s.Count > 1 ? input.ReadDouble() : 0;
                if (s.Count < 0 || s.Count > learner.Samples || !double.IsFinite(s.Mean) || !double.IsFinite(s.M2) ||
                    s.Mean < 0 || s.Mean > maximum || s.M2 < 0 || s.M2 > 64 * maximum * maximum ||
                    s.Count == 0 && s.Mean != 0 || s.Count < 2 && s.M2 != 0)
                    throw new InvalidDataException("Invalid combat estimate");
                return s;
            }
        }
        catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException or FormatException)
        {
            return Invalid();
        }
    }
}
