using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Wow.Updater;

internal static class ProtectedClientProbe
{
    internal static void Verify(string installation)
    {
        var product = ProductConfiguration.Load(installation);
        foreach (var assembly in new[] { product.ClientAssembly, "Wow.Runtime.dll", "Hardware.Dma.dll", "Hardware.KmBox.dll", "SkillScheduling.dll" })
        {
            using var stream = File.OpenRead(Path.Combine(installation, assembly));
            using var pe = new PEReader(stream);
            var metadata = pe.GetMetadataReader();
            var bodies = metadata.MethodDefinitions.Select(metadata.GetMethodDefinition)
                .Where(method => method.RelativeVirtualAddress != 0).ToArray();
            var readable = bodies.Count(method => IsReadable(pe, method.RelativeVirtualAddress));
            if (bodies.Length == 0 || readable * 2 >= bodies.Length)
                throw new InvalidDataException($"{assembly} exposes {readable}/{bodies.Length} readable method headers on disk.");

            if (!metadata.ManifestResources.Select(metadata.GetManifestResource)
                .Any(resource => metadata.GetString(resource.Name) == "ConfuserExNG.LICENSE.txt"))
                throw new InvalidDataException($"{assembly} is missing the embedded protection tool license notice.");

            if (assembly == product.ClientAssembly)
            {
                // The release tool marks generated call wrappers as PrivateScope.
                var wrappers = bodies.Count(method =>
                    (method.Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.PrivateScope);
                if (wrappers < 50)
                    throw new InvalidDataException($"{assembly} has only {wrappers} generated call wrapper candidates.");

                if (metadata.TypeDefinitions.Select(metadata.GetTypeDefinition).Select(type => metadata.GetString(type.Name))
                    .Any(name => name is "HuntController" or "HuntStallTracker" or "TaxiTravel" or "RouteFollower" or
                        "AccountWorkerRuntime" or "AccountWorkerSchedules" or "GameAutoLogin" or "GameAutoExit" or "GameRecovery" or
                        "SkillRotation" or "StatusSkillRotation"))
                    throw new InvalidDataException($"{assembly} exposes original names for core implementation types.");
            }

            Console.WriteLine($"PASS {assembly} exposes {readable}/{bodies.Length} readable method headers on disk");
        }

        if (Directory.EnumerateFiles(installation, "*.pdb", SearchOption.AllDirectories).Any())
            throw new InvalidDataException("The protected installation contains debug symbols.");
    }

    private static bool IsReadable(PEReader pe, int rva)
    {
        try { return pe.GetMethodBody(rva).GetILContent().Length != 0; }
        catch (BadImageFormatException) { return false; }
    }
}
