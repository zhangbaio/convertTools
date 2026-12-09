namespace PlatformPublisher.Kuaishou.Publishing;

public static class KuaishouCrewSuggestions
{
    private static readonly (string Name, string Gender)[] Candidates =
    [
        ("许砚诚", "男"),
        ("陆言舟", "男"),
        ("邵景行", "男"),
        ("程望舒", "男"),
        ("顾明川", "男"),
        ("沈闻溪", "男"),
        ("周叙白", "男"),
        ("方庭安", "男"),
        ("林景和", "男"),
        ("陈向南", "男"),
        ("宋云舒", "女"),
        ("叶清宁", "女"),
        ("梁映雪", "女"),
        ("温若竹", "女"),
        ("傅依晴", "女"),
        ("罗书瑶", "女"),
        ("何静秋", "女"),
        ("苏明棠", "女"),
        ("孟初晴", "女"),
        ("唐雨澄", "女"),
    ];

    public static ((string Name, string Gender) Director, (string Name, string Gender) Screenwriter,
        (string Name, string Gender) Producer) Draw(string? directorName, string? screenwriterName, string? producerName)
    {
        var currentNames = new[] { directorName?.Trim(), screenwriterName?.Trim(), producerName?.Trim() };
        var choices = Candidates.Where(person => !currentNames.Contains(person.Name, StringComparer.Ordinal)).ToArray();
        Random.Shared.Shuffle(choices.AsSpan());
        return (choices[0], choices[1], choices[2]);
    }
}
