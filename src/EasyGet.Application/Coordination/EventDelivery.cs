namespace EasyGet.Services;

/// <summary>One observer must not prevent delivery to later observers or roll back a successful save.</summary>
internal static class EventDelivery
{
    public static void Raise(Action? handlers) => Notify(handlers, static handler => handler());

    public static void Raise<T>(Action<T>? handlers, T value) => Notify(handlers, handler => handler(value));

    private static void Notify<T>(T? handlers, Action<T> invoke) where T : Delegate
    {
        if (handlers is null)
            return;
        foreach (T handler in handlers.GetInvocationList())
        {
            try { invoke(handler); }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Event subscriber failed: {ex.Message}");
            }
        }
    }
}
