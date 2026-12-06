using TheOrder.Application;

namespace TheOrder.Presentation;

public sealed class BangumiSettingsViewModel(BangumiAuthorization authorization) : AuthorizationSettingsViewModel, IDisposable
{
    public BangumiAccessContext Access => authorization.Access;
    public bool HasAuthorization => authorization.HasSavedToken;
    public bool CanTest => CanOperate && HasAuthorization;
    public bool QuickLoginAvailable => authorization.QuickLoginAvailable;
    public bool CanQuickLogin => CanOperate && QuickLoginAvailable;
    public string ConnectionAction => HasAuthorization ? "重新连接 Bangumi" : "连接 Bangumi";
    public string QuickLoginNotice => QuickLoginAvailable ? "" : "快捷登录尚未开通，可先使用手动令牌授权。";
    private bool AuthorizationExpired => Access.Rejected || authorization.RequiresLogin;
    private bool AwaitingRenewal => AuthorizationExpired && authorization.UsesQuickLogin
        && authorization.QuickLoginAvailable && !authorization.ReauthorizationRequired;
    public bool NeedsReauthorization => AuthorizationExpired && !AwaitingRenewal;
    public string Status => AwaitingRenewal ? "等待自动续期 · 暂时使用匿名访问"
        : NeedsReauthorization ? "授权已失效，请重新连接 Bangumi。" : !HasAuthorization ? "未连接 · 使用匿名访问"
        : authorization.Account is { } account ? "已连接 · " + account.Name + "（@" + account.Username + "）" : "已保存授权";
    public Task InitializeAsync() => Run(authorization.InitializeAsync, "", "正在读取本机授权…");
    public Task LoadStoredAsync() => Run(authorization.LoadStoredAsync, "", "正在读取本机授权…");
    public Task VerifyStoredOAuthAsync() => authorization.UsesQuickLogin
        ? Run(authorization.VerifyStoredOAuthAsync, "", "正在校验番组计划授权…") : Task.CompletedTask;
    public Task SaveAsync(string token) => Run(cancellation => authorization.SaveAsync(token, cancellation),
        "授权已保存，返回作品并刷新关联即可查看。", "正在验证授权…");
    public Task SignInAsync() => Run(authorization.SignInAsync, "快捷登录成功，返回作品并刷新关联即可查看。", "请在系统浏览器中登录并同意授权…");
    public Task RefreshIfDueAsync() => CanOperate && QuickLoginAvailable && authorization.NeedsRefresh
        ? Run(authorization.RefreshAsync, "", "正在续期番组计划授权…") : Task.CompletedTask;
    public Task TestAsync() => Run(authorization.TestAsync, "授权有效。", "正在验证授权…");
    public Task ClearAsync() => Run(authorization.ClearAsync, "已移除本机授权，恢复匿名访问。", "正在移除授权…");
    protected override string FailureMessage(Exception error) =>
        error is BangumiAuthorizationException ? error.Message : "番组计划授权操作未完成，请重试。";
    public void Dispose() => StopCommands();
    private static readonly System.ComponentModel.PropertyChangedEventArgs[] StateProperties = NotificationGroup(
        nameof(Busy), nameof(CanOperate), nameof(HasAuthorization), nameof(CanTest), nameof(CanQuickLogin),
        nameof(ConnectionAction), nameof(Status), nameof(NeedsReauthorization), nameof(Message));

    public override void RefreshState() => NotifyGroup(StateProperties);
}
