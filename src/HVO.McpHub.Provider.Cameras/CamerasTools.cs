using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HVO.McpHub.Provider.Cameras;

internal sealed class CamerasTools
{
    internal const string ListName = "camera_list";
    internal const string SnapshotName = "camera_get_snapshot";
    internal const string AlertsName = "camera_get_alerts";
    internal const string AlertImageName = "camera_get_alert_image";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const string JpegMediaType = "image/jpeg";

    [McpServerTool(Name = ListName, ReadOnly = true)]
    [Description("Returns status and stream metadata for the configured physical cameras.")]
    public static Task<CallToolResult> List(IBlueIrisClient client, CancellationToken cancellationToken) =>
        RunAsync(async () => AsJson(new { Cameras = await client.ListAsync(cancellationToken) }));

    [McpServerTool(Name = SnapshotName, ReadOnly = true)]
    [Description("Returns a live JPEG snapshot and metadata for an allowlisted camera.")]
    public static Task<CallToolResult> GetSnapshot(IBlueIrisClient client, CancellationToken cancellationToken,
        [Description("Camera short name.")] string camera,
        [Description("Image width from 64 to the configured maximum.")] int? width = null,
        [Description("JPEG quality from 1 to the configured maximum.")] int? quality = null,
        [Description("Blue Iris decode mode, one of -1, 0 or 1.")] int decode = -1,
        [Description("Request an image without overlays.")] bool clean = false) =>
        RunAsync(async () => AsImage(await client.GetSnapshotAsync(camera, width, quality, decode, clean, cancellationToken)));

    [McpServerTool(Name = AlertsName, ReadOnly = true)]
    [Description("Returns recent motion and AI alerts for allowlisted cameras.")]
    public static Task<CallToolResult> GetAlerts(IBlueIrisClient client, CancellationToken cancellationToken,
        [Description("Optional camera short name. Omit to include all allowlisted cameras.")] string? camera = null,
        [Description("ISO 8601 start with Z or explicit UTC offset. Defaults to 24 hours before end.")] string? start = null,
        [Description("ISO 8601 end with Z or explicit UTC offset. Defaults to now.")] string? end = null,
        [Description("Optional view: alerts, confirmed, flagged, people or vehicles.")] string? view = null,
        [Description("Optional memo search text of at most 64 characters.")] string? search = null,
        [Description("Maximum number of alerts, bounded by the provider configuration.")] int? limit = null) =>
        RunAsync(async () => AsJson(new { Alerts = await client.GetAlertsAsync(camera, start, end, view, search, limit, cancellationToken) }));

    [McpServerTool(Name = AlertImageName, ReadOnly = true)]
    [Description("Returns a JPEG and metadata for an alert belonging to an allowlisted camera.")]
    public static Task<CallToolResult> GetAlertImage(IBlueIrisClient client, CancellationToken cancellationToken,
        [Description("Alert record identifier returned by camera_get_alerts.")] string alertPath,
        [Description("Request the full JPEG image.")] bool fullJpeg = false,
        [Description("Optional width from 64 to the configured maximum.")] int? width = null,
        [Description("Optional quality from 1 to the configured maximum.")] int? quality = null) =>
        RunAsync(async () => AsImage(await client.GetAlertImageAsync(alertPath, fullJpeg, width, quality, cancellationToken)));

    private static async Task<CallToolResult> RunAsync(Func<Task<CallToolResult>> run)
    {
        try
        {
            return await run();
        }
        catch (BlueIrisException error)
        {
            var result = AsJson(new { error.Code, error.Message });
            result.IsError = true;
            return result;
        }
    }

    private static CallToolResult AsJson<T>(T value)
    {
        var json = JsonSerializer.SerializeToElement(value, Json);
        return new CallToolResult
        {
            StructuredContent = json,
            Content = [new TextContentBlock { Text = json.GetRawText() }]
        };
    }

    private static CallToolResult AsImage(CameraImage image) => new()
    {
        Content =
        [
            new TextContentBlock
            {
                Text = JsonSerializer.Serialize(new
                {
                    image.Camera, image.AlertPath, ContentType = JpegMediaType, Bytes = image.Jpeg.Length
                }, Json)
            },
            ImageContentBlock.FromBytes(image.Jpeg, JpegMediaType)
        ]
    };
}
