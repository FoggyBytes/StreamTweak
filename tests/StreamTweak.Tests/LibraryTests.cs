namespace StreamTweak.Tests;

public static partial class LibraryTests
{
    public static IEnumerable<TestCase> Cases()
    {
        foreach (var test in Reliability()) yield return test;
        yield return new("B01", "History and APPSTORES omit ambiguous names only", _ =>
        {
            var state = new GameLibraryState { Games = [
                new() { Name = "Game", Store = "Steam" }, new() { Name = " GAME ", Store = "Epic" },
                new() { Name = "Other", Store = "GOG" }] };
            Check.Equal(1, state.UniqueNames().Count, "history");
            Check.Equal("GOG", state.UniqueNames()["OTHER"].Store, "other game");
            Check.Equal("""{"Other":"GOG"}""", state.ToAppStoresJson(), "bridge");
            state.Games[1].Enabled = false;
            Check.Equal("Steam", state.UniqueNames(true)["game"].Store, "only one enabled");
            Check.Equal(1, state.UniqueNames().Count, "old sessions still ambiguous");
        });
    }
}
