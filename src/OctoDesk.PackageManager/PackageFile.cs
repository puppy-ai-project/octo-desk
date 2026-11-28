namespace OctoDesk.PackageManager;

public sealed record PackageFile(string Path, long Length, string Sha256);
public sealed record PackageSignature(string Algorithm, string KeyId, string Signature);
