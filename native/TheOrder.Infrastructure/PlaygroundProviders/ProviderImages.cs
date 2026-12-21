using System.Text.Json.Nodes;
using TheOrder.Application.Playground;
using static TheOrder.Infrastructure.PlaygroundProviders.ProviderJson;

namespace TheOrder.Infrastructure.PlaygroundProviders;

internal static class ProviderImages
{
    public const string ImageMarker = "__the_order_image";

    public static int ValidateImages(PlaygroundProviderRequest request, PlaygroundCapabilities capabilities)
    {
        ImmutableArray<PlaygroundAttachment>.Builder? images = null;
        if (request.ToolResults.Any(message => !message.Attachments.IsDefaultOrEmpty))
            throw Invalid("本地工具结果不能附带图片。");
        foreach (var message in request.Messages)
        {
            if (message.Attachments.IsDefaultOrEmpty) continue;
            if (message.Role != "user" || message.Attachments.Any(image => image is null ||
                image.ImageBase64 is null || image.Text is null || image.Text.Length != 0))
                throw Invalid("图片只能作为用户手动选择的独立图片快照发送。");
            images ??= ImmutableArray.CreateBuilder<PlaygroundAttachment>();
            if (message.Attachments.Length > PlaygroundAttachmentRules.MaximumFiles - images.Count)
                throw Invalid("本轮图片最多 4 张。");
            images.AddRange(message.Attachments);
        }
        if (images is null) return 0;
        if (request.Phase != PlaygroundPhase.Discussion || !capabilities.ImageInput)
            throw new PlaygroundProviderException(new(PlaygroundFailureKind.Unsupported,
                "当前模型的图片输入不支持或尚未核实；请先选择支持图片的模型。"));
        try
        {
            PlaygroundAttachmentRules.Validate(images.ToImmutable());
        }
        catch (ArgumentException)
        {
            throw Invalid("本轮图片格式、尺寸或容量不符合附件限制。最多 4 张、单张 4 MiB、合计 8 MiB。");
        }
        return images.Count;
    }

    private static string ImageReference(int message, int index, PlaygroundAttachment image) =>
        FormattableString.Invariant($"{message}:{index}:{PlaygroundAttachmentRules.ImageFingerprint(image)}");

    public static JsonObject Marker(int message, int index, PlaygroundAttachment image) => new()
    {
        ["type"] = ImageMarker,
        ["ref"] = ImageReference(message, index, image)
    };

    public static JsonArray ExpandImages(PlaygroundProviderRequest request, JsonArray items, int remaining)
    {
        // Tapes exclude images. Tool rounds append to the original messages, so each marker
        // binds to its exact input slot. Only the outbound HTTP copy receives the pixels.
        var result = remaining == 0 ? items : (JsonArray)items.DeepClone();
        for (int i = 0; i < result.Count; i++)
        {
            var item = result[i];
            if (item?["content"] is not JsonArray content) continue;
            for (int index = 0; index < content.Count; index++)
            {
                var type = ReadString(content[index]?["type"]);
                if (type is "image" or "input_image") throw Invalid("服务商续接状态不能保存原始图片数据。");
                if (type != ImageMarker) continue;
                if (i >= request.Messages.Length || content[index] is not JsonObject { Count: 2 } marker
                    || (request.Provider == PlaygroundProviderKind.Gemini
                        ? ReadString(item["type"]) != "user_input"
                        : ReadString(item["role"]) != "user"))
                    throw Invalid("本轮图片快照与服务商续接状态不一致，请重新发送。");
                var message = request.Messages[i];
                int slot = message.Text.Length == 0 ? index : index - 1;
                if (message.Attachments.IsDefaultOrEmpty || slot < 0 || slot >= message.Attachments.Length
                    || ReadString(marker["ref"]) != ImageReference(i, slot, message.Attachments[slot]))
                    throw Invalid("本轮图片快照在工具调用之间发生变化，请重新发送。");
                remaining--;
                var image = message.Attachments[slot];
                content[index] = request.Provider == PlaygroundProviderKind.Gemini
                    ? new JsonObject
                    {
                        ["type"] = "image",
                        ["data"] = image.ImageBase64,
                        ["mime_type"] = image.MediaType
                    }
                    : request.Provider == PlaygroundProviderKind.Claude
                    ? new JsonObject
                    {
                        ["type"] = "image",
                        ["source"] = new JsonObject
                        {
                            ["type"] = "base64",
                            ["media_type"] = image.MediaType,
                            ["data"] = image.ImageBase64
                        }
                    }
                    : new JsonObject
                    {
                        ["type"] = "input_image",
                        ["image_url"] = "data:" + image.MediaType + ";base64," + image.ImageBase64
                    };
            }
        }
        if (remaining != 0) throw Invalid("本轮图片快照与服务商续接状态不一致，请重新发送。");
        return result;
    }
}
