using static System.Buffers.Binary.BinaryPrimitives;

namespace Wow.Infrastructure.Vmm;

internal interface IWowSkillLayout
{
    IUnitLayout World { get; }
    uint Book { get; }
    uint ActionSlots { get; }
    uint MainPage { get; }
    uint PetSlots { get; }
    uint ActivePets { get; }
    uint BonusPage { get; }
    uint PageFlags { get; }
    uint KeyByCommand { get; }
    uint CommandByKey { get; }
    uint SpellNames { get; }
    uint SelectedTarget { get; }
    uint History { get; }
    uint GameClock { get; }
    uint CastSpellOffset { get; }
    uint ChannelSpellOffset { get; }
    uint ActionRequirements { get; }
    uint ActionResources { get; }
    uint SpellMisc { get; }
    uint SpellRange { get; }
    uint MiscCache { get; }
    uint CacheDifficulty { get; }
    uint WorldDifficulty { get; }
    uint KeyCommandCount { get; }
    uint KeyCommandRows { get; }
    uint OverrideKeyCount { get; }
    uint OverrideKeyRows { get; }
    uint AlternateKeys { get; }
    uint AlternateKeyFlag1 { get; }
    uint AlternateKeyFlag2 { get; }
    uint AlternateKeyFlag3 { get; }
}

internal sealed record WowSkillLayout(
    WowMonsterLayout World, uint Book, uint ActionSlots, uint MainPage, uint PetSlots, uint ActivePets,
    uint BonusPage, uint PageFlags,
    uint KeyByCommand, uint CommandByKey, uint SpellNames, uint SelectedTarget, uint History, uint GameClock,
    uint CastSpellOffset, uint ChannelSpellOffset, uint ActionRequirements, uint ActionResources,
    uint SpellMisc, uint SpellRange, uint MiscCache, uint CacheDifficulty, uint WorldDifficulty, uint KeyCommandCount, uint KeyCommandRows,
    uint OverrideKeyCount, uint OverrideKeyRows, uint AlternateKeys, uint AlternateKeyFlag1,
    uint AlternateKeyFlag2, uint AlternateKeyFlag3) : IWowSkillLayout
{
    IUnitLayout IWowSkillLayout.World => World;
}

internal static class WowSkillSignatures
{
    // Hints refer to the mapped executable for 1.60.1.71619. Globals are resolved from the matched
    // instructions every time a module is bound, so a failed validation never selects a stale RVA.
    private static readonly Anchor BookCall = new(0x1B9106E,
        "E8 ?? ?? ?? ?? 8B 55 38 85 D2 74 ?? 3B D7 74 ?? 32 C0 EB ?? 8B 55 40 48 8B C8 E8 ?? ?? ?? ?? EB ??");
    private static readonly Anchor Actions = new(0x2BBE8A0,
        "85 C9 78 ?? 81 F9 98 01 00 00 73 ?? 48 63 C1 48 8D 0D ?? ?? ?? ?? 48 8B 04 C1 C3");
    private static readonly Anchor Page = new(0x2F51080,
        "48 89 5C 24 08 44 8B 1D ?? ?? ?? ?? 44 8B 0A 41 FF C3 45 85 C9 74 ?? 48 8B 5A 08");
    private static readonly Anchor Bonus = new(0x2F51100,
        "48 89 5C 24 08 8B 05 ?? ?? ?? ?? 85 C0 78 ?? 44 8B 0A 44 8D 58 FB 45 85 C9");
    private static readonly Anchor SpecialPage = new(0x2F51900, "8B 05 ?? ?? ?? ?? C1 E8 02 83 E0 01 C3");
    private static readonly Anchor PetBar = new(0x2B46B5F,
        "83 F8 12 0F 83 ?? ?? ?? ?? 4C 8D 35 ?? ?? ?? ?? 4D 8D AE ?? ?? ?? ?? 4D 8D 6C 85 00");
    private static readonly Anchor PetGuid = new(0x2B46B0A,
        "48 39 35 ?? ?? ?? ?? 76 ?? 48 8B 0D ?? ?? ?? ?? 48 8B 49 08 EB ??");
    private static readonly Anchor Commands = new(0x23CA08F,
        "48 85 FF 74 ?? 48 8B D7 E8 ?? ?? ?? ?? 48 85 C0 74 ?? 0F B6 88 8B 00 00 00 EB ?? 32 C9 48 8D 05 ?? ?? ?? ?? 44 0F B6 F9 49 C1 E7 05");
    private static readonly Anchor Keys = new(0x23C5F2E,
        "48 8B D3 48 8D 0D ?? ?? ?? ?? 48 83 C4 20 5B E9 ?? ?? ?? ?? 48 83 C4 20 5B C3");
    private static readonly Anchor OverrideKeys = new(0x23C5EB0,
        "40 53 48 83 EC 20 48 8B D9 84 D2 74 ?? 48 8B D1 E8 ?? ?? ?? ?? 48 85 C0 74 ?? BA 02 00 00 00 90 FF CA 8B CA");
    private static readonly Anchor AlternateKeys = new(0x23C5EFA,
        "80 3D ?? ?? ?? ?? 00 74 ?? 80 3D ?? ?? ?? ?? 01 0F 94 C0 84 C0 74 ?? 80 3D ?? ?? ?? ?? 00 74 ?? 48 8B D3 48 8D 0D ?? ?? ?? ?? E8 ?? ?? ?? ?? 48 85 C0 75 ??");
    private static readonly Anchor Names = new(0x1B53FBC,
        "48 8D 0D ?? ?? ?? ?? E8 ?? ?? ?? ?? 48 8B C8 48 85 C0 74 ?? 48 63 00 85 C0 74 ?? 48 03 C8 48 89 4D 28");
    private static readonly Anchor Target = new(0x2FACE71,
        "0F 10 05 ?? ?? ?? ?? 0F 29 03 EB ?? 41 B9 E3 00 00 00");
    private static readonly Anchor History = new(0x25C3F4D, Wow71619CodeSignatures.SpellHistoryPattern);
    private static readonly Anchor ClockCall = new(0x261E988,
        "E8 ?? ?? ?? ?? 41 80 BD B0 00 00 00 00 8B F8 89 84 24 B8 00 00 00 74 ??");
    private static readonly Anchor CastSpell = new(0x2FD92D2,
        "45 8B B7 ?? ?? ?? ?? 4C 8D 8D 30 02 00 00 45 33 C0 44 89 B5 38 02 00 00");
    private static readonly Anchor ChannelSpell = new(0x2FD9A3B,
        "44 8B A0 ?? ?? ?? ?? 4C 8D 4D 77 41 8B D4 48 8D 0D ?? ?? ?? ?? 45 33 C0");
    private static readonly Anchor Availability = new(0xC5FCF1,
        "42 0F B6 8C 30 ?? ?? ?? ?? 88 4D 28 42 38 B4 30 ?? ?? ?? ?? 74 ?? 84 C9 0F 94 C0");
    private static readonly Anchor Range = new(0x2617467,
        "48 8D 48 44 BA 05 00 00 00 4C 8D 0D ?? ?? ?? ?? 41 B8 44 00 00 00 E8 ?? ?? ?? ?? 0F B7 D0 EB ?? BA 01 00 00 00 4C 8D 8C 24 90 00 00 00 45 33 C0 48 8D 0D ?? ?? ?? ??");
    private static readonly Anchor Misc = new(0x3D691BD,
        "66 3B 15 ?? ?? ?? ?? 0F B7 FA 8B F1 75 ?? 48 8B 0D ?? ?? ?? ?? 8B D6 48 83 C1 20");
    private static readonly Anchor Difficulty = new(0x26173D1,
        "44 8B E1 85 C9 74 ?? 0F B7 15 ?? ?? ?? ?? E8 ?? ?? ?? ?? 48 85 C0 74 ?? F7 00 04 04 00 00");

    internal static IWowSkillLayout Resolve(ulong module, Func<ulong, int, byte[]> read) =>
        new Fields(module, read, WowMonsterLayout.Bind(module, read));

    // One instance per session. Cache only successfully matched instructions, never a failed read.
    private sealed class Fields(ulong module, Func<ulong, int, byte[]> read, IUnitLayout world) : IWowSkillLayout
    {
        private readonly Dictionary<(uint, string), MatchResult> _matches = [];
        public IUnitLayout World => world;
        public uint Book => Match(Resolve(BookCall).Relative(1) + 0x20, "48 8D 05 ?? ?? ?? ?? 48 83 C4 28 C3").Relative(3);
        public uint ActionSlots => Resolve(Actions).Relative(18);
        public uint MainPage => Resolve(Page).Relative(8);
        public uint PetSlots
        {
            get
            {
                var pet = Resolve(PetBar);
                return Address((long)pet.Relative(12, allowModuleStart: true) + pet.Int32(19));
            }
        }
        public uint ActivePets => Resolve(PetGuid).Relative(12);
        public uint BonusPage => Resolve(Bonus).Relative(7);
        public uint PageFlags => Resolve(SpecialPage).Relative(2);
        public uint KeyByCommand => Resolve(Commands).Relative(32);
        public uint CommandByKey => Resolve(Keys).Relative(6);
        public uint SpellNames => Resolve(Names).Relative(3);
        public uint SelectedTarget => Resolve(Target).Relative(3);
        public uint History => Resolve(WowSkillSignatures.History).Relative(15);
        public uint GameClock => Match(Resolve(ClockCall).Relative(1), "8B 05 ?? ?? ?? ?? C3").Relative(2);
        public uint CastSpellOffset => Address(Resolve(CastSpell).Int32(3), allowModuleStart: true);
        public uint ChannelSpellOffset => Address(Resolve(ChannelSpell).Int32(3), allowModuleStart: true);
        public uint ActionRequirements => Address(Resolve(Availability).Int32(16));
        public uint ActionResources => Address(Resolve(Availability).Int32(5));
        public uint SpellMisc => Resolve(Range).Relative(12);
        public uint SpellRange => Resolve(Range).Relative(51);
        public uint MiscCache => Resolve(Misc).Relative(17);
        public uint CacheDifficulty => Resolve(Misc).Relative(3);
        public uint WorldDifficulty => Resolve(Difficulty).Relative(10);
        public uint KeyCommandCount => KeyCount(Resolve(Commands).Relative(9));
        public uint KeyCommandRows => KeyRows(Resolve(Commands).Relative(9));
        public uint OverrideKeyCount => KeyCount(Resolve(OverrideKeys).Relative(17));
        public uint OverrideKeyRows => KeyRows(Resolve(OverrideKeys).Relative(17));
        public uint AlternateKeys => Resolve(WowSkillSignatures.AlternateKeys).Relative(38);
        public uint AlternateKeyFlag1 => Resolve(WowSkillSignatures.AlternateKeys).Relative(2) + 1;
        public uint AlternateKeyFlag2 => Resolve(WowSkillSignatures.AlternateKeys).Relative(11) + 1;
        public uint AlternateKeyFlag3 => Resolve(WowSkillSignatures.AlternateKeys).Relative(25) + 1;

        private uint KeyCount(uint function) => Match(function + 0x1A, "83 3D ?? ?? ?? ?? FF").Relative(2) + 1;
        private uint KeyRows(uint function) => Match(function + 0x2E, "48 8B 0D ?? ?? ?? ??").Relative(3);
        private MatchResult Resolve(Anchor anchor) => Match(anchor.Hint, anchor.Pattern);
        private MatchResult Match(uint rva, string pattern)
        {
            if (_matches.TryGetValue((rva, pattern), out var known)) return known;
            var bytes = read(module + rva, pattern.Split(' ').Length);
            if (!Matches(bytes, pattern)) throw new InvalidDataException($"技能读取特征码不匹配 · 0x{rva:X}。");
            return _matches[(rva, pattern)] = new(rva, bytes);
        }
    }

    internal static bool Matches(ReadOnlySpan<byte> bytes, string pattern)
    {
        var tokens = pattern.Split(' ');
        if (bytes.Length != tokens.Length) return false;
        for (var index = 0; index < tokens.Length; index++)
            if (tokens[index] != "??" && bytes[index] != Convert.ToByte(tokens[index], 16)) return false;
        return true;
    }

    private static uint Address(long address, bool allowModuleStart = false) =>
        address >= (allowModuleStart ? 0 : 0x1000) && address < WowClientOffsets.ImageSize
            ? (uint)address : throw new InvalidDataException($"技能读取地址超出模块 · 0x{address:X}。");

    private sealed record Anchor(uint Hint, string Pattern);

    private readonly record struct MatchResult(uint Rva, byte[] Bytes)
    {
        public int Int32(int offset) => ReadInt32LittleEndian(Bytes.AsSpan(offset));
        public uint Relative(int offset, bool allowModuleStart = false) =>
            Address((long)Rva + offset + sizeof(int) + Int32(offset), allowModuleStart);
    }
}
