using System.Buffers.Binary;
using System.Text.Json;
using Hardware.Dma;
using Vmmsharp;
using Wow.Core.Accounts;
using Wow.Core.Paths;
using NativeVmm = Vmmsharp.Vmm;

namespace Wow.Infrastructure.Vmm;

internal static class WowRoutePositionProbe
{
    internal const string Command = "--capture-route-position";
    internal const string StreamCommand = "--stream-route-pose";
    internal const string MissingRuntime = "缺少 MemProcFS 运行库，请将 vmm.dll 和 LeechCore 依赖放到程序目录。";

    public static int Run(string endpoint, bool stream)
    {
        try
        {
            var device = DmaReadEndpoint.Parse(endpoint).ToString();
            if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "vmm.dll")))
                throw new InvalidOperationException(MissingRuntime);
            using var vmm = new WowReadOnlyVmm(device);
            var capture = new PositionCapture(vmm);
            if (stream)
            {
                var channel = new RouteFollowSnapshotProvider(capture.ObservePose);
                using var radar = WowSkillSnapshotProvider.Create(vmm, Wow.Core.Diagnostics.NoOpAppLogger.Instance);
                while (Console.ReadLine() is { } command && command is "pose" or "position")
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    Console.WriteLine(command == "pose"
                        ? JsonSerializer.Serialize(channel.ReadActionAsync(timeout.Token).GetAwaiter().GetResult())
                        : JsonSerializer.Serialize(radar.CaptureIdleRadar(timeout.Token)));
                }
                return 0;
            }
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var provider = new RoutePositionSnapshotProvider(capture.Observe);
            var position = provider.ReadAsync(deadline.Token).GetAwaiter().GetResult();
            Console.WriteLine(JsonSerializer.Serialize(position));
            return 0;
        }
        catch (Exception error) when (error is DllNotFoundException or BadImageFormatException)
        {
            Console.Error.WriteLine(MissingRuntime);
            return 1;
        }
        catch (OperationCanceledException) { return 2; }
        catch (Exception error) when (error is VmmException or ArgumentException or InvalidOperationException)
        {
            Console.Error.WriteLine(error is VmmException ? "无法初始化 DMA 坐标读取，请检查设备联通。" : error.Message);
            return 1;
        }
    }

    internal sealed class PositionCapture(NativeVmm vmm)
    {
        private const string ImageName = "Wow.exe";
        private readonly WowClientOffsetProfile _offsets = WowClientOffsets.Current;
        private readonly uint _positionDirtyMask = (uint)WowClientOffsets.Current.FindSection("position")!
            .Fields.Single(field => field.Name == "WorldPositionDirtyMask").Value;
        private bool _reportedReadFailure;

        public RoutePositionObservation Observe()
        {
            var process = vmm.Process(ImageName);
            if (process is null) return default;
            if (!process.IsValid) throw new IOException("尚未核实游戏进程身份。");
            var module = process.GetModuleBase(ImageName);
            if (module == 0) throw new IOException("尚未核实游戏进程模块。");
            var identity = new RouteProcess(process.PID, module);
            RouteActor? actor = null;
            try
            {
                var capture = Capture(process, identity, out actor);
                _reportedReadFailure = false;
                return new(identity, capture.Position, actor);
            }
            catch (RouteWorldUnavailableException) { return new(identity, null, Invalidated: true); }
            catch (Exception error) when (error is IOException or InvalidDataException or VmmException)
            {
                if (!_reportedReadFailure) Console.Error.WriteLine(error.Message);
                _reportedReadFailure = true;
                return new(identity, null, actor);
            }
        }

        internal (RouteActor Actor, RouteCamera Camera) ObserveCamera()
        {
            var process = vmm.Process(ImageName);
            if (process is null || !process.IsValid) throw new IOException("无法确认镜头进程");
            var module = process.GetModuleBase(ImageName);
            if (module == 0) throw new IOException("无法确认镜头模块");
            var identity = new RouteProcess(process.PID, module);
            try
            {
                var actor = ReadActor(process, identity, out var guid);
                var camera = TryReadCamera(process, module, guid);
                if (camera is null || actor != ReadActor(process, identity, out _) || process.GetModuleBase(ImageName) != module)
                    throw new IOException("镜头或角色身份未通过核验");
                return (actor, camera);
            }
            catch (RouteWorldUnavailableException ex) { throw new IOException("镜头所属世界不可用", ex); }
        }

        public RouteFollowObservation ObservePose()
        {
            var process = vmm.Process(ImageName);
            if (process is null) return default;
            if (!process.IsValid) throw new IOException("尚未核实游戏进程身份。");
            var module = process.GetModuleBase(ImageName);
            if (module == 0) throw new IOException("尚未核实游戏进程模块。");
            var identity = new RouteProcess(process.PID, module);
            RouteActor? observedActor = null;
            try
            {
                var capture = Capture(process, identity, out observedActor);
                var dead = TryReadDeath(process, capture);
                var camera = TryReadCamera(process, module, capture.Guid);
                var latest = ReadActor(process, identity, out _);
                if (latest != observedActor || process.GetModuleBase(ImageName) != module ||
                    !Read(process, capture.ActorObject + Offset("world", "ObjectGuidOffset"), 16).AsSpan().SequenceEqual(capture.Guid))
                    return new(identity, latest, null, SessionChanged: true);
                ReportReadIssue(camera is null || dead is null ? "路径快照部分字段未通过校验。" : null);
                return new(identity, observedActor, new(capture.Position, camera, dead));
            }
            catch (RouteWorldUnavailableException) { return new(identity, null, null, SessionChanged: true); }
            catch (Exception error) when (error is IOException or InvalidDataException or VmmException)
            {
                ReportReadIssue(error.Message);
                return new(identity, observedActor, null);
            }
        }

        private bool? TryReadDeath(VmmProcess process, CapturedPosition capture)
        {
            try
            {
                var healthOffset = Offset("unit-state", "HealthRawOffset");
                var maxOffset = Offset("unit-state", "HealthMaxRawOffset");
                var health = Read(process, capture.ActorObject + healthOffset, (uint)(maxOffset - healthOffset + 8));
                var current = BinaryPrimitives.ReadInt64LittleEndian(health);
                var maximum = BinaryPrimitives.ReadInt64LittleEndian(health.AsSpan((int)(maxOffset - healthOffset)));
                return maximum > 0 && current >= 0 && current <= maximum ? current == 0 : null;
            }
            catch (Exception error) when (error is IOException or InvalidDataException or VmmException) { return null; }
        }

        private void ReportReadIssue(string? message)
        {
            if (message is not null && !_reportedReadFailure) Console.Error.WriteLine(message);
            _reportedReadFailure = message is not null;
        }

        private RouteCamera? TryReadCamera(VmmProcess process, ulong module, byte[] guid)
        {
            try
            {
                ulong Camera(string name) => Offset("camera", name);
                var rootAddress = module + Camera("CameraRootPointerRva");
                var root = ReadPointer(process, rootAddress);
                var slot = root + Camera("CameraPointerOffset");
                var camera = ReadPointer(process, slot);
                var data = Read(process, camera, (uint)Camera("FollowedGuidOffset") + 16);
                var forward = Vector(Camera("ForwardXOffset"));
                var lateral = Vector(Camera("LateralVectorOffset"));
                var up = Vector(Camera("UpVectorOffset"));
                Require(data.AsSpan((int)Camera("FollowedGuidOffset"), 16).SequenceEqual(guid)
                    && Unit(forward) && Unit(lateral) && Unit(up)
                    && Math.Abs(System.Numerics.Vector3.Dot(forward, lateral)) < .02f
                    && Math.Abs(System.Numerics.Vector3.Dot(forward, up)) < .02f
                    && Math.Abs(System.Numerics.Vector3.Dot(lateral, up)) < .02f
                    && ReadPointer(process, rootAddress) == root && ReadPointer(process, slot) == camera,
                    "相机身份或方向无效。");

                var yaw = Math.Atan2(forward.Y, forward.X) * 180 / Math.PI;
                var pitch = Math.Atan2(-forward.Z, Math.Sqrt(forward.X * forward.X + forward.Y * forward.Y)) * 180 / Math.PI;
                // 71542: the existing camera block also contains the eye and horizontal FOV candidate.
                var eye = Vector(0x10);
                var fov = ReadSingle(data.AsSpan(0x40));
                return new((yaw + 360) % 360, pitch, DateTimeOffset.UtcNow)
                {
                    Projection = float.IsFinite(eye.LengthSquared()) && fov is > 0.5f and < 2.5f
                        ? new(eye, forward, lateral, up, fov) : null
                };

                System.Numerics.Vector3 Vector(ulong field)
                {
                    var index = (int)field;
                    return new(ReadSingle(data.AsSpan(index)), ReadSingle(data.AsSpan(index + 4)), ReadSingle(data.AsSpan(index + 8)));
                }
            }
            catch (Exception error) when (error is IOException or InvalidDataException or VmmException) { return null; }
        }

        private static bool Unit(System.Numerics.Vector3 value) => Math.Abs(value.LengthSquared() - 1) < .02f;

        private sealed record CapturedPosition(RoutePosition Position, byte[] Guid, ulong ActorObject);
        private sealed class RouteWorldUnavailableException : Exception { }

        private CapturedPosition Capture(VmmProcess process, RouteProcess processIdentity, out RouteActor? actor)
        {
            actor = null;
            ulong World(string name) => Offset("world", name);
            ulong Position(string name) => Offset("position", name);
            var module = processIdentity.ModuleBase;
            var managerRoot = module + World("ObjectManagerPointerRva");
            var initial = ReadActor(process, processIdentity, out var actorGuid);
            actor = initial;

            var manager = ReadPointer(process, managerRoot);
            var table = manager + World("PlayerTableOffset");
            var header = Read(process, table, 16);
            var capacity = ReadUInt64(header.AsSpan((int)World("ObjectTableCapacityOffset")));
            Require(capacity is > 0 and <= 524288, "角色表容量无效。");
            var entries = Pointer(ReadUInt64(header.AsSpan((int)World("ObjectTableEntriesPointerOffset"))));
            var stride = (int)World("ObjectTableSlotStride");
            var guidOffset = (int)World("ObjectTableSlotGuidOffset");
            var entityOffset = (int)World("ObjectTableSlotEntityPointerOffset");
            var slots = Read(process, entries, (uint)(capacity * (uint)stride));
            var slot = -1;
            for (var index = 0; index < slots.Length; index += stride)
            {
                if (!slots.AsSpan(index + guidOffset, 16).SequenceEqual(actorGuid)) continue;
                Require(slot < 0, "角色表含重复的角色标识。");
                slot = index;
            }
            Require(slot >= 0, "角色表暂未包含当前角色。");
            var entity = Pointer(ReadUInt64(slots.AsSpan(slot + entityOffset)));
            var typePointer = entity + World("TypeTablePointerOffset");
            var type = ReadPointer(process, typePointer);
            var positionOffset = ReadInt32(Read(process, type + World("PositionComponentLayoutOffset"), 4));
            var objectOffset = ReadInt32(Read(process, type + World("ObjectPointerSlotLayoutOffset"), 4));
            Require(positionOffset is >= 0 and < 0x100000 && objectOffset is >= 0 and < 0x100000, "角色组件布局无效。");
            var objectPointer = entity + (uint)objectOffset;
            var actorObject = ReadPointer(process, objectPointer);
            var backLink = actorObject + World("ObjectEntityTaggedPointerOffset");
            var objectGuid = actorObject + World("ObjectGuidOffset");
            Require((ReadUInt64(Read(process, backLink, 8)) & ~World("ObjectEntityPointerTagMask")) == entity
                && Read(process, objectGuid, 16).AsSpan().SequenceEqual(actorGuid), "角色对象身份已变化。");

            var position = entity + (uint)positionOffset;
            var xOffset = (int)Position("WorldXOffset");
            var data = Read(process, position, (uint)Position("WorldZOffset") + 4);
            Require((ReadUInt32(data.AsSpan((int)Position("PositionFlagsOffset"))) & _positionDirtyMask) == 0, "坐标缓存暂未更新。");
            var x = ReadSingle(data.AsSpan(xOffset));
            var y = ReadSingle(data.AsSpan((int)Position("WorldYOffset")));
            var z = ReadSingle(data.AsSpan((int)Position("WorldZOffset")));
            Require(ValidCoordinate(x) && ValidCoordinate(y) && ValidCoordinate(z), "坐标值无效。");

            actor = ReadActor(process, processIdentity, out _);
            Require(actor == initial && ReadPointer(process, managerRoot) == manager
                && Read(process, table, 16).AsSpan().SequenceEqual(header)
                && Read(process, entries + (uint)slot, (uint)stride).AsSpan().SequenceEqual(slots.AsSpan(slot, stride))
                && ReadPointer(process, typePointer) == type && ReadPointer(process, objectPointer) == actorObject
                && (ReadUInt64(Read(process, backLink, 8)) & ~World("ObjectEntityPointerTagMask")) == entity
                && Read(process, objectGuid, 16).AsSpan().SequenceEqual(actorGuid)
                && (ReadUInt32(Read(process, position + Position("PositionFlagsOffset"), 4)) & _positionDirtyMask) == 0
                && process.GetModuleBase(ImageName) == module, "读取期间角色、地图或坐标状态已变化。");
            return new(new RoutePosition(initial.Map, new HuntRoutePoint((decimal)x, (decimal)y, (decimal)z), DateTimeOffset.UtcNow),
                actorGuid, actorObject);
        }

        private RouteActor ReadActor(VmmProcess process, RouteProcess identity, out byte[] guid)
        {
            ulong World(string name) => Offset("world", name);
            var root = identity.ModuleBase + World("WorldPointerRva");
            var value = ReadUInt64(Read(process, root, 8));
            if (value == 0)
            {
                Require(ReadUInt64(Read(process, root, 8)) == 0, "路径快照所属世界在读取期间变化。");
                throw new RouteWorldUnavailableException();
            }
            var world = Pointer(value);
            var guidOffset = World("LocalPlayerGuidOffset");
            var mapDelta = (int)(World("MapIdOffset") - guidOffset);
            var actor = Read(process, world + guidOffset, (uint)(mapDelta + sizeof(uint)));
            guid = actor[..16];
            if (!guid.AsSpan().ContainsAnyExcept((byte)0))
            {
                Require(ReadUInt64(Read(process, root, 8)) == world &&
                    Read(process, world + guidOffset, (uint)actor.Length).AsSpan().SequenceEqual(actor),
                    "路径快照所属的角色或世界已变化。");
                throw new RouteWorldUnavailableException();
            }
            var high = ReadUInt64(actor.AsSpan(8));
            Require((high >> (int)World("GuidTypeShift")) == World("PlayerGuidType") &&
                ReadUInt64(Read(process, root, 8)) == world, "路径快照所属的角色或世界已变化。");
            return new(identity, ReadUInt64(actor), high, world, ReadUInt32(actor.AsSpan(mapDelta)));
        }

        private ulong Offset(string group, string field) => _offsets.FindSection(group)!.RequireObserved(field).Value;

        private static bool ValidCoordinate(float value) => float.IsFinite(value) && Math.Abs(value) <= 1_000_000f;

        private static byte[] Read(VmmProcess process, ulong address, uint size)
        {
            var data = process.MemRead(address, size, NativeVmm.FLAG_NOCACHE);
            return data is not null && data.Length == size ? data : throw new IOException("DMA 读取未返回完整数据。");
        }

        private static ulong ReadPointer(VmmProcess process, ulong address) => Pointer(ReadUInt64(Read(process, address, 8)));
        private static ulong Pointer(ulong value) => value is >= 0x10000 and < 0x800000000000 && (value & 7) == 0
            ? value : throw new InvalidDataException("指针链包含无效地址。");
        private static void Require(bool condition, string error) { if (!condition) throw new InvalidDataException(error); }
        private static ulong ReadUInt64(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt64LittleEndian(bytes);
        private static uint ReadUInt32(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        private static int ReadInt32(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadInt32LittleEndian(bytes);
        private static float ReadSingle(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadSingleLittleEndian(bytes);
    }
}
