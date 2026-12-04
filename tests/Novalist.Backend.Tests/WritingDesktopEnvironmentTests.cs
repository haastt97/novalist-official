using System.Diagnostics;
using System.Globalization;
using Novalist.Backend.Tests.TestHelpers;
using Novalist.Core.Models;
using Novalist.Core.Services;
using Xunit;

namespace Novalist.Backend.Tests;

[CollectionDefinition(DisableParallelization = true)]
public sealed class WritingDesktopEnvironmentCollection;

[Collection<WritingDesktopEnvironmentCollection>]
public sealed class WritingDesktopEnvironmentTests
{
    [Fact]
    public void WorkspaceIdentifiesTheDesktopProcessAndToleratesAnUnavailablePid()
    {
        using var settings = new TempDir();
        using var process = Process.GetCurrentProcess();
        const string variable = "NOVALIST_DESKTOP_PID";
        var previous = Environment.GetEnvironmentVariable(variable);
        try
        {
            Environment.SetEnvironmentVariable(variable, process.Id.ToString(CultureInfo.InvariantCulture));
            using var live = new Workspace(settings.Path);
            var profile = WritingOperationJournal.OperationId(Environment.MachineName + "\n" + Path.GetFullPath(settings.Path));
            Assert.Equal(new WritingHistoryOwner(profile, process.Id, process.StartTime.ToUniversalTime().Ticks, "0"), live.WritingDesktop);

            Environment.SetEnvironmentVariable(variable, "-1");
            using var unavailable = new Workspace(settings.Path);
            Assert.Null(unavailable.WritingDesktop);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, previous);
        }
    }
}
