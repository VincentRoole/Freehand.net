namespace Freehand.Voice.Models;

/// <summary>ASR 模型目录中的一个文件。</summary>
public sealed record ModelFileEntry(
    string LocalName,
    string SourceRelativePath,
    long Size,
    string? Sha256);

/// <summary>ASR 模型 GigaAM RNN-T 的描述。</summary>
public sealed record ModelDescriptor(
    string Id,
    string DisplayName,
    string FolderName,
    string DefaultBaseUri,
    IReadOnlyList<ModelFileEntry> Files,
    int MaxSymbolsPerStep = 10);

/// <summary>模型文件的下载进度。</summary>
public sealed record DownloadProgress(
    string FileName,
    long BytesDownloaded,
    long TotalBytes,
    double BytesPerSecond,
    int FileIndex,
    int FileCount);

/// <summary>GigaAM RNN-T 的 ONNX 产物的本地文件名。</summary>
public static class GigaAmFiles
{
    public const string Encoder = "v3_rnnt_encoder.onnx";
    public const string Decoder = "v3_rnnt_decoder.onnx";
    public const string Joint = "v3_rnnt_joint.onnx";
    public const string Vocab = "v3_vocab.txt";
}

/// <summary>支持的本地 GigaAM 模型目录（与 MyASR 的目录布局兼容）。</summary>
public static class ModelCatalog
{
    private const string GigaAmV3Base = "https://huggingface.co/istupakov/gigaam-v3-onnx/resolve/main/";
    private const string GigaAmV4Base = "https://huggingface.co/tdavron/gigaam-v4-onnx/resolve/f3593533d23224e61377f6ad33664f02f6eccd73/";

    public static readonly ModelDescriptor GigaAmV4E2eInt8 = new(
        Id: "gigaam-v4-e2e-rnnt-int8",
        DisplayName: "GigaAM v4 e2e (RU/EN, RNN-T, int8 — с пунктуацией)",
        FolderName: "gigaam-v4-e2e-int8",
        DefaultBaseUri: GigaAmV4Base,
        Files:
        [
            new(GigaAmFiles.Encoder, "int8/v4_e2e_rnnt_encoder.int8.onnx", 244_219_701, "49e6c4663e11d6c1ebccdf4cf7dbf055d10f166c18fab2f7ee91e78dabc899d7"),
            new(GigaAmFiles.Decoder, "int8/v4_e2e_rnnt_decoder.int8.onnx", 4_599_970, "087ea392f825547ecc707e37f091d31ab211ec3ca2ee23dd86298d07621d4545"),
            new(GigaAmFiles.Joint, "int8/v4_e2e_rnnt_joint.int8.onnx", 2_712_926, "7f827da91e0663858b729100c6ee729ed6ad767d3d5f558cae2a9eafda77bd37"),
            new(GigaAmFiles.Vocab, "int8/v4_e2e_rnnt_vocab.txt", 9_982, "4af4f59269ff664ea6a55838b12fa0cb5e07bd5e019202b4d38b3fbc9275e923"),
        ],
        MaxSymbolsPerStep: 10);

    public static readonly ModelDescriptor GigaAmV4E2eFp32 = new(
        Id: "gigaam-v4-e2e-rnnt-fp32",
        DisplayName: "GigaAM v4 e2e (RU/EN, RNN-T, fp32 — с пунктуацией)",
        FolderName: "gigaam-v4-e2e-fp32",
        DefaultBaseUri: GigaAmV4Base,
        Files:
        [
            new(GigaAmFiles.Encoder, "fp32/v4_e2e_rnnt_encoder.onnx", 951_219_861, "6f6c21e67fa8a531fd8321a4a8bd502404932a076d61b19d7036a509b5d64e3f"),
            new(GigaAmFiles.Decoder, "fp32/v4_e2e_rnnt_decoder.onnx", 4_599_970, "087ea392f825547ecc707e37f091d31ab211ec3ca2ee23dd86298d07621d4545"),
            new(GigaAmFiles.Joint, "fp32/v4_e2e_rnnt_joint.onnx", 2_712_926, "7f827da91e0663858b729100c6ee729ed6ad767d3d5f558cae2a9eafda77bd37"),
            new(GigaAmFiles.Vocab, "fp32/v4_e2e_rnnt_vocab.txt", 9_982, "4af4f59269ff664ea6a55838b12fa0cb5e07bd5e019202b4d38b3fbc9275e923"),
        ],
        MaxSymbolsPerStep: 10);

    public static readonly ModelDescriptor GigaAmV3E2eInt8 = new(
        Id: "gigaam-v3-e2e-rnnt-int8",
        DisplayName: "GigaAM v3 e2e (RU, RNN-T, int8 — с пунктуацией)",
        FolderName: "gigaam-v3-e2e-int8",
        DefaultBaseUri: GigaAmV3Base,
        Files:
        [
            new(GigaAmFiles.Encoder, "v3_e2e_rnnt_encoder.int8.onnx", 224_570_477, null),
            new(GigaAmFiles.Decoder, "v3_e2e_rnnt_decoder.int8.onnx", 1_159_170, null),
            new(GigaAmFiles.Joint, "v3_e2e_rnnt_joint.int8.onnx", 687_791, null),
            new(GigaAmFiles.Vocab, "v3_e2e_rnnt_vocab.txt", 13_354, null),
        ]);

    public static readonly ModelDescriptor GigaAmV3E2eFp32 = new(
        Id: "gigaam-v3-e2e-rnnt-fp32",
        DisplayName: "GigaAM v3 e2e (RU, RNN-T, fp32 — с пунктуацией)",
        FolderName: "gigaam-v3-e2e-fp32",
        DefaultBaseUri: GigaAmV3Base,
        Files:
        [
            new(GigaAmFiles.Encoder, "v3_e2e_rnnt_encoder.onnx", 885_084_534, null),
            new(GigaAmFiles.Decoder, "v3_e2e_rnnt_decoder.onnx", 4_599_910, null),
            new(GigaAmFiles.Joint, "v3_e2e_rnnt_joint.onnx", 2_712_896, null),
            new(GigaAmFiles.Vocab, "v3_e2e_rnnt_vocab.txt", 13_354, null),
        ]);

    public static readonly ModelDescriptor GigaAmV3Int8 = new(
        Id: "gigaam-v3-rnnt-int8",
        DisplayName: "GigaAM v3 (RU, RNN-T, int8 — без пунктуации)",
        FolderName: "gigaam-v3-int8",
        DefaultBaseUri: GigaAmV3Base,
        Files:
        [
            new(GigaAmFiles.Encoder, "v3_rnnt_encoder.int8.onnx", 224_570_473, null),
            new(GigaAmFiles.Decoder, "v3_rnnt_decoder.int8.onnx", 842_048, null),
            new(GigaAmFiles.Joint, "v3_rnnt_joint.int8.onnx", 366_698, null),
            new(GigaAmFiles.Vocab, GigaAmFiles.Vocab, 198, null),
        ]);

    public static readonly ModelDescriptor GigaAmV3 = new(
        Id: "gigaam-v3-rnnt",
        DisplayName: "GigaAM v3 (RU, RNN-T, fp32 — без пунктуации)",
        FolderName: "gigaam-v3",
        DefaultBaseUri: GigaAmV3Base,
        Files:
        [
            new(GigaAmFiles.Encoder, GigaAmFiles.Encoder, 885_084_534, null),
            new(GigaAmFiles.Decoder, GigaAmFiles.Decoder, 3_331_429, null),
            new(GigaAmFiles.Joint, GigaAmFiles.Joint, 1_440_448, null),
            new(GigaAmFiles.Vocab, GigaAmFiles.Vocab, 198, null),
        ]);

    /// <summary>自动选择时按优先级排列的所有支持模型。</summary>
    public static IReadOnlyList<ModelDescriptor> All { get; } =
        [GigaAmV4E2eInt8, GigaAmV4E2eFp32, GigaAmV3E2eFp32, GigaAmV3E2eInt8, GigaAmV3Int8, GigaAmV3];

    /// <summary>磁盘上没有已安装模型时使用的默认模型。</summary>
    public static ModelDescriptor Default => GigaAmV4E2eInt8;

    /// <summary>按标识符或文件夹名称查找模型（不区分大小写）。</summary>
    public static ModelDescriptor? TryFind(string? idOrFolder)
    {
        if (string.IsNullOrWhiteSpace(idOrFolder))
        {
            return null;
        }

        var trimmed = idOrFolder.Trim();
        return All.FirstOrDefault(m =>
            m.Id.Equals(trimmed, StringComparison.OrdinalIgnoreCase)
            || m.FolderName.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
    }
}
