namespace Installer.UnitTests;

/// <summary>
/// The live MySQL tests share one server and one database (EPACS_TEST_MYSQL). xUnit runs test
/// classes in parallel by default; in one collection they run one class at a time.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class LiveMySql
{
    public const string Name = "live MySQL";
}
