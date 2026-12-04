using FluentAssertions;
using Juice.Audit.Export;
using Juice.Audit.Tests.Host.Sample;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Juice.Audit.Tests
{
    /// <summary><c>AddJuiceAudit</c>: an app picks where its access records go by <c>Audit:Mode</c>, with no code change.</summary>
    public sealed class AddJuiceAuditTests
    {
        private static IConfiguration Settings(params (string Key, string? Value)[] values) =>
            new ConfigurationBuilder()
                .AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value)))
                .Build();

        private static string? Exporter(IServiceCollection services) =>
            services.Single(d => d.ServiceType == typeof(IAuditExporter)).ImplementationType?.Name;

        [Theory(DisplayName = "AddJuiceAudit: Audit:Mode picks the exporter")]
        [InlineData("InProcess", "InProcessAuditExporter")]
        [InlineData("remote", "GrpcAuditExporter")]
        public void The_mode_picks_the_exporter(string mode, string exporter)
        {
            var configuration = Settings(("Audit:Mode", mode), ("Audit:Grpc:Address", "http://audit:8080"),
                ("ConnectionStrings:SqlServerConnection", "Server=.;Database=audit"));

            var services = new ServiceCollection().AddJuiceAudit(configuration);

            Exporter(services).Should().Be(exporter);
        }

        [Theory(DisplayName = "AddJuiceAudit: a missing or unknown mode fails at registration")]
        [InlineData(null)]
        [InlineData("Local")]
        public void The_mode_is_required(string? mode)
        {
            var register = () => new ServiceCollection().AddJuiceAudit(Settings(("Audit:Mode", mode)));

            register.Should().Throw<InvalidOperationException>()
                .Which.Message.Should().Contain("Audit:Mode").And.Contain("Remote").And.Contain("InProcess");
        }

        [Fact(DisplayName = "AddJuiceAudit: Remote with no collector address fails at registration")]
        public void Remote_needs_an_address()
        {
            var register = () => new ServiceCollection().AddJuiceAudit(Settings(("Audit:Mode", "Remote")));

            register.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("Audit:Grpc:Address");
        }

        [Fact(DisplayName = "ConfigureAuditDefault and ConfigureAuditGrpcClient register without Audit:Mode, as on 10.7.0")]
        public void The_older_entry_points_do_not_read_the_mode()
        {
            var inProcess = new ServiceCollection().ConfigureAuditDefault(
                Settings(("ConnectionStrings:SqlServerConnection", "Server=.;Database=audit")));
            var remote = new ServiceCollection().ConfigureAuditGrpcClient(o => o.Address = new Uri("http://audit:8080"));

            Exporter(inProcess).Should().Be("InProcessAuditExporter");
            Exporter(remote).Should().Be("GrpcAuditExporter");
        }

        [Fact(DisplayName = "AddAuditPipeline without Audit:Mode fails with the 10.7.0 message")]
        public void The_pipeline_still_requires_the_mode()
        {
            var register = () => new ServiceCollection()
                .AddMessaging(m => m.AddAuditPipeline<SampleOrderContext>(Settings()));

            register.Should().Throw<InvalidOperationException>().WithMessage(
                "Audit:Mode is not set. Set it to Remote (a separate audit service) or " +
                "InProcess (this app's own audit database), in the \"Audit\" section.");
        }

        [Fact(DisplayName = "AddAuditPipeline: Remote without an address fails with the 10.7.0 message")]
        public void The_pipeline_still_names_the_address()
        {
            var register = () => new ServiceCollection()
                .AddMessaging(m => m.AddAuditPipeline<SampleOrderContext>(Settings(("Audit:Mode", "Remote"))));

            register.Should().Throw<InvalidOperationException>().WithMessage(
                "Audit:Mode is Remote but the audit collector has no address: set Audit:Grpc:Address " +
                "(e.g. https://audit:7285), or the Address in ConfigureGrpcClient.");
        }
    }
}
