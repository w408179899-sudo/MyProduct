using System.Collections.Immutable;
using System.Text.Json;
using DecisionPlanning;

internal sealed record Scenario(DateOnly Start, int Days, Persona[] Personas, ActivitySpec[] Activities, Situation Initial)
{
    public static Scenario Load(string path, JsonSerializerOptions options)
    {
        var text = DecisionFiles.ReadJsonText(path);
        try
        {
            using var document = JsonDocument.Parse(text);
            // Dictionary deserialization can overwrite an earlier key before validation.
            DecisionFiles.ValidateJsonKeys(document.RootElement);
            return document.RootElement.Deserialize<Scenario>(options)
                ?? throw new InvalidDataException("The scenario is empty.");
        }
        catch (JsonException error)
        {
            var location = error.LineNumber is { } line ? $" on line {line + 1}" : "";
            throw new InvalidDataException($"Invalid JSON or field type{location}.", error);
        }
        catch (InvalidOperationException error)
        {
            throw new InvalidDataException("Invalid JSON value or Unicode escape.", error);
        }
    }

    public static Scenario Example()
    {
        static ActivitySpec Sample(string id, string category, string module, string interest, int cost = 15,
            bool once = false) => new(id, category, module, ImmutableDictionary<string, int>.Empty
                .Add(interest, 3).Add(category, 1), 5, 45)
            {
                EnergyPerHour = cost, Repeatable = !once
            };

        return new(new DateOnly(2026, 12, 23), 90,
            Enumerable.Range(1, 100).Select(i => Persona.Generate($"demo-{i:D3}", 20261223)).ToArray(),
            [
                Sample("自由打怪", "combat", "hunt", "exploration", 30),
                Sample("定点打怪", "combat", "hunt", "growth", 25),
                Sample("更换区域", "exploration", "hunt", "combat", 20),
                Sample("采药", "collection", "gather", "production") with { Provides = ["herbs"] },
                Sample("挖矿", "collection", "gather", "economy") with { Provides = ["ore"] },
                Sample("钓鱼", "leisure", "fish", "collection", 4),
                Sample("拍卖出售", "economy", "auction", "collection", 8, true) with { DayEnd = DayEndPolicy.Finish },
                Sample("扫拍卖行", "economy", "auction", "leisure", 8),
                Sample("整理银行", "collection", "bank", "economy", 5, true),
                Sample("收邮件", "social", "mail", "economy", 2, true) with { MaxMinutes = 8 },
                Sample("学习技能", "growth", "study", "combat", 8, true),
                Sample("练专业", "production", "study", "growth") with { DayEnd = DayEndPolicy.Resume },
                Sample("探索地图", "exploration", "travel", "growth"),
                Sample("逛街", "leisure", "walk", "exploration", -5),
                Sample("做任务", "growth", "quest", "exploration", 20) with { DayEnd = DayEndPolicy.Resume },
                Sample("换装备", "growth", "equipment", "economy", 5, true),
                Sample("炼金", "production", "craft", "economy") with { Requires = ["herbs"], DayEnd = DayEndPolicy.Reevaluate },
                Sample("锻造", "production", "craft", "collection") with { Requires = ["ore"], DayEnd = DayEndPolicy.Reevaluate },
                Sample("聊天", "social", "chat", "leisure", -10),
                Sample("休息", "leisure", "rest", "social", -60)
            ], new());
    }

    public void Validate()
    {
        if (Start == default || Days is < 1 or > 366 || Start.DayNumber > DateOnly.MaxValue.DayNumber - (Days - 1)
            || Personas is not { Length: > 0 } || Personas.Any(p => p is null)
            || Personas.DistinctBy(p => p.Id).Count() != Personas.Length
            || Activities is null || Initial is null)
            throw new ArgumentException("Invalid scenario. Use unique personas, a valid date, 1..366 days and an initial situation.");
        foreach (var persona in Personas) persona.Validate();
        Initial.ValidateAndNormalize();
    }
}
