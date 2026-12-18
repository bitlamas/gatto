using Gatto.Extensions;

namespace Gatto.Tests.Support;

//records a yes for every source a test put in a home, since a launch under test has nobody to ask
internal static class AcceptedHome
{
    internal static void AcceptAll(string home)
    {
        foreach (var src in ExtensionDiscovery.Discover(Path.Combine(home, "extensions")))
            AcceptedRecord.Accept(home, src.Name, ExtensionDiscovery.ContentHash(src));
    }
}
