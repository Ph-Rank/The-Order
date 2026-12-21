namespace TheOrder.Presentation;

public sealed class VndbSettingsViewModel(VndbAuthorization authorization) : AuthorizationSettingsViewModel
{
    public VndbAccount? ConnectedAccount =>
        authorization.ConnectedAccount is { Access: not VndbListAccess.Read } account
        ? account
        : null;
    public bool Connected => authorization.Account is not null;
    public bool CanTest => CanOperate && Connected;

    public string Status => authorization.NeedsReauthorization ? "授权已失效，请更新令牌。"
        : authorization.Account is { } account ? "已连接 · " + account.Username : "未连接";

    public Task InitializeAsync() => Run(authorization.InitializeAsync, "", "正在读取本机授权…");

    public Task<bool> SaveAsync(string token) => Run(cancellation => authorization.SaveAsync(token, cancellation),
        "已保存授权。", "正在验证授权…");

    public Task TestAsync() => Run(authorization.TestAsync, "授权有效。", "正在验证授权…");
    public Task ClearAsync() => Run(authorization.ClearAsync, "已断开 VNDB。", "正在移除授权…");

    public async Task WriteAsync(CollectionUpdate update, VndbAccount account, CancellationToken cancellation)
    {
        try
        {
            await authorization.WriteAsync(update, account, cancellation);
        }
        finally
        {
            RefreshState();
        }
    }

    protected override string? FailureMessage(Exception error) => error is CollectionSyncException
        ? error.Message
        : null;

    private static readonly System.ComponentModel.PropertyChangedEventArgs[] StateProperties = NotificationGroup(
        nameof(Connected), nameof(Status), nameof(Message), nameof(Busy), nameof(CanOperate), nameof(CanTest));

    public override void RefreshState() => NotifyGroup(StateProperties);
}
