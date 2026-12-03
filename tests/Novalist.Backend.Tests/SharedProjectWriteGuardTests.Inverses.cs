using System.Text.Json;
using Xunit;

namespace Novalist.Backend.Tests;

public sealed partial class SharedProjectWriteGuardTests
{
    [Fact]
    public async Task SharedRelationshipsReachEveryEntryInAListAndTheInverseBoxStaysOutOfTheSharedValue()
    {
        await using var fixture = await SharedProjectFixture.StartAsync();
        var rowan = await fixture.Desktop.InvokeAsync<JsonElement>("entities/create", "character", "Rowan");
        var tess = await fixture.Desktop.InvokeAsync<JsonElement>("entities/create", "character", "Tess");
        var source = await fixture.Desktop.InvokeAsync<JsonElement>("entities/get", "character", fixture.CharacterId);
        var relationships = source.GetProperty("sharedFields").GetProperty("metadata").GetProperty("relationships").GetGuid();
        var focus = Guid.NewGuid();
        await fixture.Desktop.InvokeAsync("collaboration/acquireField", fixture.SessionId, relationships, focus);
        await fixture.Desktop.InvokeAsync("collaboration/writeField", fixture.SessionId, relationships, focus,
            "[{\"role\":\"mentor\",\"target\":\"Rowan, Tess\",\"inverseRole\":\"student\"}]");
        await fixture.Desktop.InvokeAsync("collaboration/releaseField", fixture.SessionId, relationships, focus);

        foreach (var target in new[] { rowan, tess })
        {
            var entry = await fixture.Desktop.InvokeAsync<JsonElement>("entities/get", "character", target.GetProperty("id").GetString());
            var back = Assert.Single(entry.GetProperty("relationships").EnumerateArray());
            Assert.Equal("student", back.GetProperty("role").GetString());
            // A shared entry's rows are one value every participant writes. A
            // role read off another entry a moment ago is not something to
            // edit against, so none is offered.
            Assert.Empty(await fixture.Desktop.InvokeAsync<string[]>(
                "entities/relationshipInverses", "character", target.GetProperty("id").GetString()));
        }

        Assert.Empty(await fixture.Desktop.InvokeAsync<string[]>(
            "entities/relationshipInverses", "character", fixture.CharacterId));
    }
}
