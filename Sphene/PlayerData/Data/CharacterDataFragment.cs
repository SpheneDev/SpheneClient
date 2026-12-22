namespace Sphene.PlayerData.Data;

public class CharacterDataFragment
{
    public string CustomizePlusScale { get; set; } = string.Empty;
    public HashSet<FileReplacement> FileReplacements { get; set; } = [];
    public string GlamourerString { get; set; } = string.Empty;
    public uint MinionOrMountTypeId { get; set; } = 0;
    public bool MinionOrMountIsMount { get; set; } = false;
}
