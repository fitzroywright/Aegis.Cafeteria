using Aegis.Cafeteria.Presentation;
using Xunit;

namespace Aegis.Cafeteria.UnitTests.Presentation;

public sealed class CustomerRefreshStateTests
{
    [Fact]
    public async Task LateSyncAndHistoryCannotUndoCheckoutForSameEmployee()
    {
        var state = new CustomerRefreshState();
        decimal cashier = 14300m, display = 14300m;
        int purchases = 0;
        var sync = new TaskCompletionSource<decimal>(TaskCreationOptions.RunContinuationsAsynchronously);
        var history = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task LoadSummary(Task<decimal> response)
        {
            long request = state.BeginRefresh();
            decimal value = await response;
            if (state.IsCurrentRefresh(request)) cashier = display = value;
        }

        async Task LoadHistory(Task<int> response)
        {
            long request = state.BeginHistory();
            int count = await response;
            if (state.IsCurrentHistory(request)) purchases = count;
        }

        Task oldSync = LoadSummary(sync.Task);
        Task oldHistory = LoadHistory(history.Task);
        await LoadSummary(Task.FromResult(14050m));
        await LoadHistory(Task.FromResult(1));
        sync.SetResult(14300m);
        history.SetResult(0);
        await Task.WhenAll(oldSync, oldHistory);
        Assert.Equal(14050m, cashier);
        Assert.Equal(cashier, display);
        Assert.Equal(1, purchases);
    }

    [Fact]
    public void ClearingOrSwitchingEmployeesInvalidatesAllPendingWork()
    {
        var state = new CustomerRefreshState();
        long lookup = state.BeginLookup();
        long summary = state.BeginRefresh();
        long history = state.BeginHistory();
        state.ChangeSelection();
        Assert.False(state.IsCurrentLookup(lookup));
        Assert.False(state.IsCurrentRefresh(summary));
        Assert.False(state.IsCurrentHistory(history));
    }

    [Fact]
    public void BackgroundRefreshDoesNotSupersedeANewEmployeeLookup()
    {
        var state = new CustomerRefreshState();
        long old = state.BeginLookup();
        long latest = state.BeginLookup();
        state.BeginRefresh();
        state.BeginHistory();
        Assert.False(state.IsCurrentLookup(old));
        Assert.True(state.IsCurrentLookup(latest));
    }
}
