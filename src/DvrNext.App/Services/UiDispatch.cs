using Avalonia.Threading;

namespace DvrNext.App.Services;

/// <summary>Ponto único de despacho para a UI. Testes sem cabeça substituem PostOverride por execução inline.</summary>
internal static class UiDispatch
{
    internal static Action<Action>? PostOverride { get; set; }

    public static void Post(Action action)
    {
        if (PostOverride is { } handler) { handler(action); return; }
        Dispatcher.UIThread.Post(action);
    }

    public static Task InvokeAsync(Action action)
    {
        if (PostOverride is { } handler)
        {
            try { handler(action); return Task.CompletedTask; }
            catch (Exception ex) { return Task.FromException(ex); }
        }
        return Dispatcher.UIThread.InvokeAsync(action).GetTask();
    }
}
