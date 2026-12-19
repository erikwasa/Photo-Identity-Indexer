namespace PhotoIdentity.Web;

/// <summary>Plain messages for Archive video step codes that need the operator (#1039).</summary>
public static class VideoProcessingStatusMessages
{
    public const string FaceModelsInstallCommand =
        "./models/install-models.ps1 -Id yunet-2023mar-fp32,sface-2021dec-fp32";

    /// <returns>A message, or null when the code needs no action.</returns>
    public static string? ForResult(string? code) => code switch
    {
        "video-faces-models-missing" =>
            "Videos are waiting for faces, but the YuNet and SFace face models are not installed. " +
            "Install them, then run Advance archive again:",
        "video-faces-not-configured" =>
            "Videos are waiting for faces, but the face analysis configuration (repository root and " +
            "model directory) is not set. Set it up and install the face models, then run Advance archive again:",
        _ => null
    };
}
