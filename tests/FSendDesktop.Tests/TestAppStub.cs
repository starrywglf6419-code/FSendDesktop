namespace FSendDesktop;

public class TestDispatcherQueue
{
    public bool TryEnqueue(Action action) => false;
}

public static class App
{
    public static TestDispatcherQueue? UiQueue => null;
}
