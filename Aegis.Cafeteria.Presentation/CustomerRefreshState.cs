namespace Aegis.Cafeteria.Presentation;

// Accessed on the UI thread, including when applying completed background reads.
public sealed class CustomerRefreshState
{
    private long selection;
    private long summary;
    private long history;

    // Refreshing the currently displayed employee must not cancel a new lookup.
    public long BeginLookup() => ++selection;
    public bool IsCurrentLookup(long request) => request == selection;

    public long BeginRefresh() => ++summary;
    public bool IsCurrentRefresh(long request) => request == summary;

    public void ChangeSelection()
    {
        selection++;
        summary++;
        history++;
    }

    // History belongs to the displayed summary, even when the ID hasn't changed.
    public long BeginHistory() => ++history;
    public bool IsCurrentHistory(long request) => request == history;
}
