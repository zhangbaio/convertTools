using PlatformPublisher.Kuaishou.Publishing;
using Xunit;

namespace PlatformPublisher.Kuaishou.Tests;

public sealed class KuaishouCrewSuggestionsTests
{
    [Fact]
    public void DrawReturnsThreeDistinctNamesWithValidGenders()
    {
        var (director, screenwriter, producer) = KuaishouCrewSuggestions.Draw(null, null, null);
        var crew = new[] { director, screenwriter, producer };

        Assert.Equal(3, crew.Select(person => person.Name).Distinct(StringComparer.Ordinal).Count());
        Assert.All(crew, person =>
        {
            Assert.False(string.IsNullOrWhiteSpace(person.Name));
            Assert.Contains(KuaishouFormChoices.Genders, option => option.Value == person.Gender);
        });
    }

    [Fact]
    public void DrawAgainExcludesEveryNameAlreadyInTheForm()
    {
        var first = KuaishouCrewSuggestions.Draw(null, null, null);
        var next = KuaishouCrewSuggestions.Draw($" {first.Director.Name} ", first.Screenwriter.Name, first.Producer.Name);

        var previousNames = new[] { first.Director.Name, first.Screenwriter.Name, first.Producer.Name };
        var newNames = new[] { next.Director.Name, next.Screenwriter.Name, next.Producer.Name };
        Assert.Empty(previousNames.Intersect(newNames, StringComparer.Ordinal));
    }
}
