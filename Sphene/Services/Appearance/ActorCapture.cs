namespace Sphene.Services.Appearance;

internal sealed record ActorCapture(string Name, uint HomeWorldId, int ObjectIndex, nint Address, ObservedModelCapture?[] Models, bool IsHuman);
