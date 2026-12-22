namespace RustBuild.Core;

// Where a Rust install keeps its game content, and how to recognise it:
//   • Unity builds (the classic client and dedicated server): <root>\Bundles\*.bundle
//   • Ferrite builds (Rust's new engine):                     <root>\data\content\client.fpack (+ store\, skins\)
// The editor reads Unity .bundle files with libs/BundleIO and Ferrite packs with libs/FerriteContent. Detection is by the install ROOT folder only; callers that accept a content folder itself
// (PoolCompare.ResolveBundlesDir, ServerPrefabSource.BundlesDir) keep their own resolution.

/// <summary>The kind of Rust install a folder is, by its content layout.</summary>
public enum ClientKind { None, Unity, Ferrite }

/// <summary>Recognises Rust client / server installs by their content folder and resolves where the content lives.</summary>
public static class ClientLayout
{
    /// <summary>The Unity content folder under an install root.</summary>
    public const string UnityDirName = "Bundles";

    /// <summary>What a folder must contain to count as a Rust install (for error messages).</summary>
    public const string MissingHint = @"no Bundles\ (Unity) or data\content\ (Ferrite) folder";

    /// <summary>The layout of an install root: Unity when it has Bundles\, Ferrite when it has data\content\.</summary>
    public static ClientKind Detect(string root)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return ClientKind.None;
        root = root.TrimEnd('\\', '/');
        if (Directory.Exists(Path.Combine(root, UnityDirName))) return ClientKind.Unity;
        if (Directory.Exists(Path.Combine(Path.Combine(root, "data"), "content"))) return ClientKind.Ferrite;
        return ClientKind.None;
    }

    public static bool IsUnity(string root) => Detect(root) == ClientKind.Unity;

    public static bool IsFerrite(string root) => Detect(root) == ClientKind.Ferrite;

    /// <summary>True for any recognised Rust install (Unity or Ferrite).</summary>
    public static bool IsClientRoot(string root) => Detect(root) != ClientKind.None;

    /// <summary>The folder holding the install's content: Bundles\ for Unity, data\content\ for Ferrite.
    /// Falls back to root\Bundles for an unrecognised folder (the historical behaviour of every call site).</summary>
    public static string ContentDir(string root)
    {
        if (string.IsNullOrWhiteSpace(root)) return null;
        root = root.TrimEnd('\\', '/');
        return Detect(root) switch
        {
            ClientKind.Unity => Path.Combine(root, UnityDirName),
            ClientKind.Ferrite => Path.Combine(Path.Combine(root, "data"), "content"),
            _ => Path.Combine(root, UnityDirName),
        };
    }

    /// <summary>Human-readable layout description for logs and the About panel.</summary>
    public static string Describe(string root) => Detect(root) switch
    {
        ClientKind.Unity => "Unity (Bundles\\)",
        ClientKind.Ferrite => "Ferrite (data\\content\\*.fpack)",
        _ => "unknown",
    };
}