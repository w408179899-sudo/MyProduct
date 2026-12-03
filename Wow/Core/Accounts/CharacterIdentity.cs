using Wow.Core.Skills;

namespace Wow.Core.Accounts;

internal sealed record CharacterIdentity(SkillGameSession Session, string Name);
