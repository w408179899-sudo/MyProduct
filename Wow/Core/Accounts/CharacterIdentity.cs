using Wow.Core.Skills;

namespace Wow.Core.Accounts;

internal sealed record CharacterIdentity(SkillGameSession Session, string Name, int? Level = null, byte? ClassId = null,
    ulong? WalletCopper = null);
