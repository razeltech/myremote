namespace MyRemote.FileTransfer;

public sealed record FileOfferMetadata(
    string TransferId,
    string FileName,
    long TotalBytes,
    string Sha256Hex,
    string[]? PastedNames = null,
    int PastedCount = 0)
{
    /// <summary>True when the file is a <see cref="FileBundle"/> made by copy and paste, not a file to keep.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsBundle => PastedNames is not null;
}

public sealed record FileTransferProgress(
    string TransferId,
    string FileName,
    long BytesTransferred,
    long TotalBytes,
    bool IsCompleted,
    bool IsCancelled,
    string? ErrorMessage = null,
    string? SavedPath = null)
{
    public double Percentage => TotalBytes <= 0 ? 100.0 : Math.Clamp(BytesTransferred * 100.0 / TotalBytes, 0.0, 100.0);
}
