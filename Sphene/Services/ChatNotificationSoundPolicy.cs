namespace Sphene.Services;

/// <summary>
/// Pure incoming-chat sound gate. Own messages are filtered before this runs;
/// the policy only decides whether an incoming message is attended or silent.
/// </summary>
public static class ChatNotificationSoundPolicy
{
    public static bool ShouldPlay(bool conversationIsFocused)
        => !conversationIsFocused;
}
