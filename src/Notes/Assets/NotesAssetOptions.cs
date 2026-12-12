namespace framework_backend;

public sealed class NotesAssetOptions
{
    public bool Enabled { get; set; }
    public string Endpoint { get; set; } = "";
    public string Bucket { get; set; } = "";
    public string Region { get; set; } = "auto";
    public string AccessKeyId { get; set; } = "";
    public string SecretAccessKey { get; set; } = "";
    public bool ForcePathStyle { get; set; }
    public int MaxBytes { get; set; } = 10 * 1024 * 1024;
    public int MaxDimension { get; set; } = 8192;
    public long MaxDecodedPixels { get; set; } = 16_777_216;
    public int MaxFrames { get; set; } = 64;
    public int MaxConcurrentWrites { get; set; } = 2;
    public int MaxWritesPerActor { get; set; } = 2;
    public int MaxConcurrentReads { get; set; } = 8;
    public int MaxReadsPerActor { get; set; } = 4;
    public long MaxOwnerBytes { get; set; } = 1024L * 1024 * 1024;
    public int MaxPendingPerActor { get; set; } = 32;
    public int DeadlineSeconds { get; set; } = 30;
    public int UploadLifetimeHours { get; set; } = 24;
    public string[] ContentTypes { get; set; } = ["image/png", "image/jpeg", "image/webp", "image/gif"];

    public static NotesAssetOptions Read(IConfiguration configuration)
    {
        var options = new NotesAssetOptions();
        configuration.GetSection("NotesAssets").Bind(options);
        options.ValidateLimits();
        return options;
    }

    public void ValidateLimits()
    {
        if (MaxBytes is < 1 or > 32 * 1024 * 1024 || MaxDimension is < 1 or > 16384 ||
            MaxDecodedPixels is < 1 or > 67_108_864 || MaxFrames is < 1 or > 128 ||
            MaxConcurrentWrites is < 1 or > 16 || MaxWritesPerActor < 1 || MaxWritesPerActor > MaxConcurrentWrites ||
            MaxConcurrentReads is < 1 or > 64 || MaxReadsPerActor < 1 || MaxReadsPerActor > MaxConcurrentReads ||
            MaxOwnerBytes < MaxBytes || MaxPendingPerActor is < 1 or > 1024 ||
            DeadlineSeconds is < 1 or > 120 || UploadLifetimeHours is < 1 or > 168 ||
            ContentTypes.Length == 0 || ContentTypes.Any(type =>
                type is not ("image/png" or "image/jpeg" or "image/webp" or "image/gif")))
            throw new InvalidOperationException("NotesAssets contains invalid or unsafe resource limits.");
    }

    public bool HasStorageConfiguration => Enabled &&
        Uri.TryCreate(Endpoint, UriKind.Absolute, out var uri) && uri.Scheme == "https" &&
        uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0 &&
        uri.AbsolutePath == "/" && !string.IsNullOrWhiteSpace(Bucket) &&
        !string.IsNullOrWhiteSpace(Region) && !string.IsNullOrWhiteSpace(AccessKeyId) &&
        !string.IsNullOrWhiteSpace(SecretAccessKey);
}
