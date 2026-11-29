namespace Sphene.Services.WorkbenchCapture;

public static class WorkbenchCaptureValidationResultExtensions
{
    public static void ThrowIfInvalid(this WorkbenchCaptureValidationResult result)
    {
        if (!result.IsValid) throw new InvalidDataException(string.Join(" ", result.Errors));
    }
}
