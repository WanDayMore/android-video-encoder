using System.IO;
using System.Net.Http;

namespace AndroidVidStream.Desktop.Vision;

public sealed class ModelDownloadManager
{
    public const string YuNetFileName = "face_detection_yunet_2023mar.onnx";
    public const string PalmFileName = "palm_detection_mediapipe_2023feb.onnx";

    public const string YuNetUrl =
        "https://github.com/opencv/opencv_zoo/raw/main/models/face_detection_yunet/face_detection_yunet_2023mar.onnx";
    public const string PalmUrl =
        "https://github.com/opencv/opencv_zoo/raw/main/models/palm_detection_mediapipe/palm_detection_mediapipe_2023feb.onnx";

    private static readonly HttpClient SharedHttp = new()
    {
        Timeout = TimeSpan.FromSeconds(60),
    };

    private readonly string _modelsDir;

    public string ModelsDirectory => _modelsDir;
    public string YuNetModelPath => Path.Combine(_modelsDir, YuNetFileName);
    public string PalmModelPath => Path.Combine(_modelsDir, PalmFileName);

    public ModelDownloadManager(string? modelsDirectory = null)
    {
        _modelsDir = modelsDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AndroidVidStream",
            "models");
    }

    public async Task<string> EnsureYuNetModelAsync(CancellationToken ct = default) =>
        await EnsureModelAsync(YuNetModelPath, YuNetUrl, minBytes: 50_000, ct).ConfigureAwait(false);

    public async Task<string> EnsurePalmModelAsync(CancellationToken ct = default) =>
        await EnsureModelAsync(PalmModelPath, PalmUrl, minBytes: 500_000, ct).ConfigureAwait(false);

    private async Task<string> EnsureModelAsync(string destinationPath, string url, long minBytes, CancellationToken ct)
    {
        if (File.Exists(destinationPath) && new FileInfo(destinationPath).Length >= minBytes)
        {
            return destinationPath;
        }

        Directory.CreateDirectory(_modelsDir);
        var tempPath = destinationPath + ".download";

        try
        {
            using var response = await SharedHttp.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            await using (var remoteStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var fileStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await remoteStream.CopyToAsync(fileStream, ct).ConfigureAwait(false);
            }

            if (new FileInfo(tempPath).Length < minBytes)
            {
                throw new InvalidDataException($"Downloaded ONNX model at {url} was smaller than expected.");
            }

            File.Move(tempPath, destinationPath, overwrite: true);
            return destinationPath;
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { /* ignore */ }
            }
        }
    }
}
