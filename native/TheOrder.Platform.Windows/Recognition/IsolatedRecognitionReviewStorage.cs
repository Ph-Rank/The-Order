namespace TheOrder.Platform.Windows;

public sealed class IsolatedRecognitionReviewStorage(NativeConfiguration configuration) : IRecognitionReviewStorage
{
    private readonly SemaphoreSlim queue = new(1, 1);

    public Task<RecognitionReviewDocuments> ReadAsync(CancellationToken cancellation) =>
        NativeProfileAccess.RunPinnedAsync(configuration, queue, root =>
        {
            if (configuration.Profile is { } profile)
                return new RecognitionReviewDocuments(profile.ReadComponent(ProfileComponents.Recognition), null);
            byte[]? Read(string name)
            {
                try
                {
                    using var stream = WindowsFilesystemIdentity.OpenChecked(Path.Combine(root, name));
                    if (stream.Length > RecognitionReviewFile.MaximumBytes)
                        throw new InvalidDataException(UiText.Get("核对队列超过 16 MiB，原文件已保留。"));
                    var bytes = new byte[(int)stream.Length];
                    stream.ReadExactly(bytes);
                    return bytes;
                }
                catch (FileNotFoundException)
                {
                    return null;
                }
            }
            var native = Read(ProfileComponents.Recognition);
            return new RecognitionReviewDocuments(native, native is null ? Read("metadata-matching.json") : null);
        }, cancellation);

    public Task WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellation) =>
        NativeProfileAccess.RunFileAsync(configuration, queue, root =>
        {
            cancellation.ThrowIfCancellationRequested();
            if (bytes.Length > RecognitionReviewFile.MaximumBytes)
                throw new InvalidDataException(UiText.Get("核对队列过大，未保存。"));
            return NativeProfileAccess.WriteComponentAsync(configuration, root, ProfileComponents.Recognition,
                bytes, cancellation);
        }, cancellation);

}
