namespace Juice.Audit.Tests
{
    /// <summary>
    /// The test classes that create, migrate and write the shared audit database. Run in parallel they race on creating
    /// it ("Database 'audit_qa' already exists"), so they run one at a time.
    /// </summary>
    [CollectionDefinition(Name, DisableParallelization = true)]
    public sealed class DatabaseCollection
    {
        public const string Name = "Database";
    }
}
