using Elsa.Common.Services;
using Elsa.Workflows.Runtime.Entities;
using Elsa.Workflows.Runtime.Stores;

namespace Elsa.Workflows.Runtime.UnitTests.Services;

public class ActivityExecutionStatsServiceTests
{
    [Fact]
    public async Task GetStatsAsync_TellsFaultedCanceledAndUnfinishedApart()
    {
        var store = new MemoryActivityExecutionStore(new MemoryStore<ActivityExecutionRecord>());
        var statuses = new[] { ActivityStatus.Completed, ActivityStatus.Faulted, ActivityStatus.Faulted, ActivityStatus.Canceled, ActivityStatus.Running };
        await store.SaveManyAsync(statuses.Select((status, index) => new ActivityExecutionRecord
        {
            Id = index.ToString(), WorkflowInstanceId = "run", ActivityId = "a", ActivityNodeId = "a", ActivityType = "Test",
            StartedAt = DateTimeOffset.UnixEpoch.AddSeconds(index), Status = status,
            CompletedAt = status == ActivityStatus.Completed ? DateTimeOffset.UnixEpoch.AddMinutes(1) : null
        }));

        var stats = await new ActivityExecutionStatsService(store).GetStatsAsync("run", "a");

        Assert.Equal((5, 1, 4, 2, 1), (stats.StartedCount, stats.CompletedCount, stats.UncompletedCount, stats.FaultedCount, stats.CanceledCount));
    }
}
