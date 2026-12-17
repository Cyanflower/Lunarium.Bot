using Lunarium.Bot.Archive.E2ETests.Support;

namespace Lunarium.Bot.Archive.E2ETests;

[CollectionDefinition(Name)]
public sealed class ArchiveE2ECollection : ICollectionFixture<ArchiveE2EFixture>
{
    public const string Name = "ArchiveE2E";
}
