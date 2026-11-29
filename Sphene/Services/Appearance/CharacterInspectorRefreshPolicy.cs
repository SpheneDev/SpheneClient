namespace Sphene.Services.Appearance;

internal static class CharacterInspectorRefreshPolicy
{
    public static bool IsExpectedCancellation(Exception exception, CancellationToken token)
        => exception is OperationCanceledException && token.IsCancellationRequested;
}
