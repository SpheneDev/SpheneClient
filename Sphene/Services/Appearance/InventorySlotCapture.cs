namespace Sphene.Services.Appearance;

internal sealed record InventorySlotCapture(int InventorySlot, uint ItemId, uint GlamourId, byte Stain1, byte Stain2, bool IsEmpty);
