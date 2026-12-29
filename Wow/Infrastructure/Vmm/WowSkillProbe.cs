using System.Text.Json;
using Hardware.Dma;
using Vmmsharp;
using Wow.Core.Diagnostics;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal static class WowSkillProbe
{
    internal const string Command = "--capture-skill-catalog";
    internal const string PreviewCommand = "--capture-skill-preview";
    internal const string CharacterCommand = "--capture-character-name";
    internal const string CleanupNpcCommand = "--capture-cleanup-npc";
    internal const string CampNpcCommand = "--capture-camp-npcs";
    internal const string BagInventoryCommand = "--capture-bag-inventory";
    internal const string QuiverArrowsCommand = "--capture-quiver-arrows";

    internal static int Run(string endpoint, string command)
    {
        try
        {
            var initial = command == PreviewCommand
                ? JsonSerializer.Deserialize<SkillCatalog>(Console.ReadLine() ?? "null") : null;
            using var vmm = new WowReadOnlyVmm(DmaReadEndpoint.Parse(endpoint).ToString());
            using var provider = new WowSkillSnapshotProvider(new WowSkillReader(vmm), new ProbeLog(), initialCatalog: initial);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            var output = command switch
            {
                CharacterCommand => JsonSerializer.Serialize(provider.ReadDeviceCharacterNameAsync(deadline.Token).GetAwaiter().GetResult()),
                CleanupNpcCommand => JsonSerializer.Serialize(provider.ReadCleanupNpcAsync(deadline.Token).GetAwaiter().GetResult()),
                CampNpcCommand => JsonSerializer.Serialize(provider.ReadCampNpcsAsync(deadline.Token).GetAwaiter().GetResult()),
                BagInventoryCommand => JsonSerializer.Serialize(provider.ReadBagInventoryAsync(deadline.Token).GetAwaiter().GetResult()),
                QuiverArrowsCommand => JsonSerializer.Serialize(provider.ReadQuiverArrowStockAsync(deadline.Token).GetAwaiter().GetResult()),
                _ => JsonSerializer.Serialize(provider.ReadCatalogAsync(deadline.Token).GetAwaiter().GetResult())
            };
            Console.WriteLine(output);
            return 0;
        }
        catch (OperationCanceledException) { return 2; }
        catch (Exception error) when (error is IOException or InvalidOperationException or InvalidDataException or JsonException or
            ArgumentException or VmmException or DllNotFoundException or BadImageFormatException)
        {
            Console.Error.WriteLine(error is DllNotFoundException or BadImageFormatException
                ? WowRoutePositionProbe.MissingRuntime : error.Message);
            return 1;
        }
    }

    private sealed class ProbeLog : IAppLogger
    {
        public void Info(string eventName, IReadOnlyDictionary<string, object?>? fields = null) { }
        public void Warn(string eventName, IReadOnlyDictionary<string, object?>? fields = null) =>
            Console.Error.WriteLine(fields?.GetValueOrDefault("reason") ?? eventName);
        public void Error(string eventName, Exception exception, IReadOnlyDictionary<string, object?>? fields = null) =>
            Console.Error.WriteLine(exception.Message);
    }
}
