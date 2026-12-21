using TheOrder.Domain;

namespace TheOrder.Presentation;

public enum OnlineState
{
    Idle,
    Loading,
    Loaded,
    Empty,
    Offline,
    Unauthorized,
    RateLimited,
    Error,
    Refreshing,
    CredentialCorrupt
}

public sealed record OnlineCard(string Id, string Title, ImageAddress? CoverKey, string Subtitle)
{
    public string CatalogNumber => "#" + Id;
}

public sealed record CatalogAccessNotice(string Title, string Message);

// Each catalog host owns its own selection. Pagination, related media, refresh
// and the initial read must all belong to the same visit and account.
public sealed class CatalogSelection(OnlineViewModel online)
{
    private CancellationTokenSource? stop;
    private long account;
    private CatalogPresentationEntry? entry;

    public CancellationToken Token => stop?.Token ?? new(true);
    public bool Active => stop is not null && account == online.AuthGeneration;

    public bool Accepts(CancellationToken request) => Active && Token == request;

    public CatalogPresentationEntry? Entry => Active ? entry : null;

    public CancellationToken Begin()
    {
        var previous = stop;
        stop = new();
        var request = stop.Token;
        account = online.AuthGeneration;
        entry = null;
        previous?.Cancel();
        previous?.Dispose();
        return request;
    }

    public async Task<CatalogPresentationEntry?> ReadAsync(CatalogPresentationService presentations,
        string id, CancellationToken request, bool refresh = false)
    {
        if (!Accepts(request)) return null;
        var result = await presentations.GetAsync(id, refresh, request);
        if (!Accepts(request)) return null;
        return entry = result;
    }

    public void Cancel()
    {
        var previous = stop;
        stop = null;
        entry = null;
        previous?.Cancel();
        previous?.Dispose();
    }
}

public sealed class OnlineViewModel(IOnlineCatalog catalog, INextMoeSettings credentials,
    OnlineLibraryClient library, WorkspaceViewModel workspace) : ObservableState, IAsyncDisposable
{
    private string query = "";
    private long resultAccount;
    private CatalogRows<OnlineCard> cards = NewResults();

    private static CatalogRows<OnlineCard> NewResults() => new(2000, card => card.Id);

    private readonly PageRequest search = new(), connection = new();
    private readonly ViewOperations operations = new();
    private CancellationTokenSource? mutationStop;
    private int credentialOperations;
    private long credentialGeneration;

    public string Query
    {
        get => query;
        set
        {
            if (query == value) return;
            query = value;
            ClearSearch("");
            Changed();
        }
    }

    public OnlineState SearchState { get; private set; }
    public CatalogSelection Discovery => field ??= new(this);
    public OnlineState ConnectionState { get; private set; }
    public string SearchMessage { get; private set; } = "";
    public string CredentialMessage { get; private set; } = UiText.Get("仅用于隔离开发资料；尚未检查密钥。");
    public string ConnectionMessage { get; private set; } = UiText.Get("尚未测试连接。");
    public IReadOnlyList<OnlineCard> Items => cards.Items;
    public ImageAddress? DetailCoverKey => Discovery.Entry is { } entry
        ? ImageAddress.Remote(entry.Work.CoverUrl, entry.Work.FetchedAt)
        : null;
    public bool SearchBusy => SearchState is OnlineState.Loading or OnlineState.Refreshing;
    public bool SearchLoading => SearchState == OnlineState.Loading;
    public string? PaginationCursor => resultAccount == AuthGeneration && !cards.Full ? cards.Next : null;
    public bool CanLoadMore => !SearchBusy && PaginationCursor is not null;
    public bool HasCredential { get; private set; }
    private bool credentialChecked;

    public bool CanAccessCatalog => credentials.CatalogAvailable
        && (credentials.CurrentStatus?.Mode != NextMoeAccessMode.ApiKey || HasCredential);

    public CatalogAccessNotice? CatalogReminder
    {
        get
        {
            if (CanAccessCatalog) return null;
            var mode = credentials.CurrentStatus?.Mode;
            if (mode == NextMoeAccessMode.Account)
                return new(UiText.Get("NextMoe 登录需要恢复"), UiText.Get("请前往设置重新登录 NextMoe 后继续在线识别，本地书架仍可使用。"));
            if (!credentialChecked) return null;
            if (mode != NextMoeAccessMode.ApiKey)
                return new(UiText.Get("NextMoe 访问状态暂不可用"), UiText.Get("请前往设置检查当前访问方式。本地书架仍可使用，不会自动更换账号或移除登录资料。"));
            return new(UiText.Get("请检查当前 API Key"),
                UiText.Get("当前选择了自定义 API Key。请在设置中检查密钥，或改用 NextMoe 账号、匿名访问。"));
        }
    }

    private long accessGeneration;

    public void RefreshAccessState()
    {
        if (operations.Stopped) return;
        InvalidateSearch();
        if (accessGeneration != AuthGeneration && CanAccessCatalog && ConnectionState == OnlineState.Unauthorized)
        {
            ConnectionState = OnlineState.Idle;
            ConnectionMessage = UiText.Get("访问方式已更新，请测试当前连接。");
            Changed(nameof(ConnectionState));
            Changed(nameof(ConnectionMessage));
        }
        accessGeneration = AuthGeneration;
        Changed(nameof(CanAccessCatalog));
        Changed(nameof(CatalogReminder));
    }

    public long AuthGeneration => credentials.AuthContext.Generation;
    public bool SettingsBusy => credentialOperations > 0 || ConnectionState == OnlineState.Loading;

    public Task SearchAsync(bool more = false) => operations.Run(() => SearchCore(more));

    private async Task SearchCore(bool more)
    {
        if (more) InvalidateSearch();
        if (SearchBusy || more && !CanLoadMore) return;
        var requested = Query.Trim();
        if (requested.Length == 0) return;
        var next = more ? cards.Next : null;
        var auth = AuthGeneration;
        await search.RunAsync(async cancellation =>
        {
            if (!more)
            {
                cards = NewResults();
                resultAccount = auth;
                SearchMessage = UiText.Get("正在搜索在线目录…");
            }
            SearchState = more ? OnlineState.Refreshing : OnlineState.Loading;
            NotifySearch();
            if (cancellation.IsCancellationRequested || auth != AuthGeneration) return;
            // Explicit references are looked up only at the configured catalog endpoint.
            // Bare numeric names (for example "1984") remain ordinary title searches.
            OnlinePage page;
            if (requested.Length > 1 && requested[0] == '#' && char.IsAsciiDigit(requested[1])
                || requested.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                || requested.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                if (!NextMoeProtocol.TryParseWork(requested, out var id))
                    throw new OnlineException(OnlineFailure.InvalidRequest);
                page = new([await catalog.DetailsAsync(id, false, cancellation)], null);
            }
            else page = await catalog.SearchAsync(requested, next, cancellation);
            if (cancellation.IsCancellationRequested || auth != AuthGeneration) return;
            cards.Publish(page.Items.Select(w => new OnlineCard(w.Id, CatalogLanguage.Title(w),
                ImageAddress.Remote(w.CoverUrl, w.FetchedAt), string.Join(" · ", w.Developers))),
                more, page.NextCursor, cancellation);
            SearchState = Items.Count == 0 ? OnlineState.Empty : OnlineState.Loaded;
            SearchMessage = Items.Count == 0
                ? UiText.Get(cards.Next is null ? "本次搜索没有结果。" : "本页暂无可显示的作品。")
                : UiText.Format($"已加载 {Items.Count} 部作品。");
            if (page.NextCursor is not null && cards.Next is null)
                SearchMessage += UiText.Get(" 分页标记重复，已停止加载。");
            if (cards.Full) SearchMessage += UiText.Get(" 已达到结果上限，请缩小搜索范围。");
        }, error =>
        {
            if (auth != AuthGeneration)
            {
                ClearSearch(UiText.Get("凭据已改变，请重新搜索。"));
                return;
            }
            if (error is not null)
                (SearchState, SearchMessage) = Failure(error, "搜索已取消。", "在线搜索未完成，请重试。");
            NotifySearch();
        }, operations.Token);
    }

    private void InvalidateSearch()
    {
        if (resultAccount != AuthGeneration && SearchState != OnlineState.Idle)
            ClearSearch(UiText.Get("凭据已改变，请重新搜索。"));
    }

    private void ClearSearch(string message)
    {
        cards = NewResults();
        SearchState = OnlineState.Idle;
        SearchMessage = message;
        if (search.Cancel()) NotifySearch();
    }

    public void CancelSearch()
    {
        if (!search.Cancel()) return;
        SearchState = Items.Count > 0 ? OnlineState.Loaded : OnlineState.Idle;
        SearchMessage = UiText.Get("搜索已取消。");
        NotifySearch();
    }

    public void ReportNumberCopied(bool success)
    {
        SearchMessage = UiText.Get(success ? "已复制目录编号，可用于手动关联。" : "未能复制编号，请重试。");
        Changed(nameof(SearchMessage));
    }

    public void ResetBrowsing()
    {
        var hadSearch = SearchState != OnlineState.Idle || !string.IsNullOrWhiteSpace(Query);
        Discovery.Cancel();
        ClearSearch(hadSearch ? UiText.Get("内容设置已改变，请重新搜索。") : "");
    }

    public void Leave()
    {
        if (SearchBusy) CancelSearch();
        Discovery.Cancel();
        mutationStop?.Cancel();
        if (!connection.Cancel()) return;
        if (ConnectionState == OnlineState.Loading)
        {
            ConnectionState = OnlineState.Idle;
            ConnectionMessage = UiText.Get("连接测试已取消。");
            NotifyConnection();
        }
    }

    public Task AddWishlistAsync(string workId) => operations.Run(() => Mutate(c => library.AddAsync(workId, c)));

    public Task<bool> RefreshEntryAsync(string id, Func<LibraryEntry, WorkMetadata, CancellationToken,
        Task<bool>>? confirmRedirect = null)
        => operations.Run(() => Mutate(c => library.RefreshAsync(id, c, confirmRedirect), id));

    public Task RemoveWishlistAsync(string id) => operations.Run(() => Mutate(c => library.RemoveWishlistAsync(id, c)));

    private async Task<bool> Mutate(Func<CancellationToken, Task<ClientResult>> action, string? detailId = null)
    {
        if (mutationStop is not null) return false;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(operations.Token);
        mutationStop = stop;
        try
        {
            var result = await workspace.ApplyLibraryChangeAsync(async cancellation =>
            {
                try
                {
                    return await action(cancellation);
                }
                catch (OnlineException e)
                {
                    return new(ClientOutcome.ValidationFailure, e.Message);
                }
            }, detailId, cancellation: stop.Token);
            return result.IsCommitted;
        }
        finally
        {
            mutationStop = null;
        }
    }

    public Task CheckCredentialAsync() => operations.Run(async () =>
    {
        var generation = credentialGeneration;
        try
        {
            var present = await credentials.HasCredentialAsync(operations.Token);
            if (operations.Stopped || generation != credentialGeneration) return;
            credentialChecked = true;
            HasCredential = present;
            CredentialMessage = present ? UiText.Get("已保存隔离开发密钥。") : UiText.Get("尚未保存隔离开发密钥。");
        }
        catch (OperationCanceledException) { }
        catch (OnlineException e)
        {
            if (generation == credentialGeneration)
            {
                CredentialMessage = e.Message;
                ConnectionState = State(e);
                ConnectionMessage = e.Message;
            }
        }
        catch (Exception)
        {
            if (generation == credentialGeneration) CredentialMessage = UiText.Get("凭据状态检查未完成，请重试。");
        }
        finally
        {
            if (!operations.Stopped && generation == credentialGeneration)
            {
                credentialChecked = true;
                NotifyCredentials();
            }
        }
    });

    public Task<bool> SaveCredentialAsync(string secret) => operations.Run(() => CredentialMutation(secret));

    public Task ClearCredentialAsync() => operations.Run(() => CredentialMutation(null));

    private async Task<bool> CredentialMutation(string? secret)
    {
        var generation = ++credentialGeneration;
        credentialOperations++;
        Leave();
        ConnectionState = OnlineState.Idle;
        ConnectionMessage = UiText.Get("凭据正在更新，旧连接测试已作废。");
        CredentialMessage = secret is null ? UiText.Get("正在移除隔离开发密钥…") : UiText.Get("正在保存隔离开发密钥…");
        ClearSearch("");
        NotifyCredentials();
        try
        {
            if (secret is null)
                await credentials.ClearAsync(operations.Token);
            else await credentials.SaveAsync(secret, operations.Token);
            if (operations.Stopped || generation != credentialGeneration) return false;
            credentialChecked = true;
            HasCredential = secret is not null;
            CredentialMessage = HasCredential ? UiText.Get("密钥已使用 Windows 账户保护保存。") : UiText.Get("隔离开发密钥已移除。");
            ConnectionState = OnlineState.Idle;
            ConnectionMessage = HasCredential ? UiText.Get("密钥已更改，请测试连接。") : UiText.Get("尚未保存密钥，无法测试连接。");
            return true;
        }
        catch (OperationCanceledException)
        {
            if (generation == credentialGeneration) CredentialMessage = UiText.Get("凭据操作已取消，请检查当前状态。");
            return false;
        }
        catch (Exception e)
        {
            if (generation == credentialGeneration)
            {
                CredentialMessage = e is OnlineException online ? online.Message : UiText.Get("凭据操作失败，请重试。");
                ConnectionState = e is OnlineException failure ? State(failure) : OnlineState.Error;
                ConnectionMessage = UiText.Get("凭据操作未完成；未宣称密钥已保存或移除。");
            }
            return false;
        }
        finally
        {
            credentialOperations--;
            if (!operations.Stopped) NotifyCredentials();
        }
    }

    public Task TestConnectionAsync() => operations.Run(() =>
    {
        var auth = AuthGeneration;
        return connection.RunAsync(async token =>
        {
            ConnectionState = OnlineState.Loading;
            ConnectionMessage = UiText.Get("正在验证目录访问权限…");
            NotifyConnection();
            if (!token.IsCancellationRequested && auth == AuthGeneration)
                await catalog.TestConnectionAsync(token);
        }, error =>
        {
            if (auth != AuthGeneration)
                (ConnectionState, ConnectionMessage) = (OnlineState.Idle, UiText.Get("访问方式已更新，请测试当前连接。"));
            else if (error is not null)
                (ConnectionState, ConnectionMessage) = Failure(error, "连接测试已取消。", "连接测试未完成，请重试。");
            else
            {
                ConnectionState = OnlineState.Loaded;
                ConnectionMessage = "连接成功：当前访问方式可读取公开目录。";
            }
            NotifyConnection();
        }, operations.Token);
    });

    private static (OnlineState, string) Failure(Exception error, string cancelled, string failed) => error switch
    {
        OperationCanceledException => (OnlineState.Idle, UiText.Get(cancelled)),
        OnlineException online => (State(online), online.Message),
        _ => (OnlineState.Error, UiText.Get(failed))
    };

    private static OnlineState State(OnlineException e) => e.Failure switch
    {
        OnlineFailure.Offline => OnlineState.Offline,
        OnlineFailure.NoCredential or OnlineFailure.InvalidCredential or OnlineFailure.Unauthorized or
            OnlineFailure.Forbidden or OnlineFailure.LoginRequired => OnlineState.Unauthorized,
        OnlineFailure.RateLimited => OnlineState.RateLimited,
        OnlineFailure.CredentialStorageCorrupt => OnlineState.CredentialCorrupt,
        _ => OnlineState.Error
    };

    private static readonly System.ComponentModel.PropertyChangedEventArgs[] SearchProperties = NotificationGroup(
        nameof(Items), nameof(SearchState), nameof(SearchMessage), nameof(SearchBusy), nameof(SearchLoading),
        nameof(CanLoadMore));

    private void NotifySearch() => NotifyGroup(SearchProperties);

    private void NotifyConnection()
    {
        Changed(nameof(ConnectionMessage));
        Changed(nameof(ConnectionState));
        Changed(nameof(SettingsBusy));
    }

    private void NotifyCredentials()
    {
        Changed(nameof(CredentialMessage));
        Changed(nameof(HasCredential));
        Changed(nameof(CanAccessCatalog));
        Changed(nameof(CatalogReminder));
        NotifyConnection();
    }

    public async ValueTask DisposeAsync()
    {
        if (operations.Stopped) return;
        var drain = operations.DisposeAsync();
        Leave();
        await drain;
    }
}
