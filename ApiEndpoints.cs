using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace GameCrossSave;

public static class ApiEndpoints
{
    private const string AuthorHomeUrl = "https://space.bilibili.com/1736447535";
    private const string ReleasesPageUrl = "https://github.com/AlucardXEvil/GameCrossSave/releases/latest";
    private const string GitHubLatestApiUrl = "https://api.github.com/repos/AlucardXEvil/GameCrossSave/releases/latest";

    private static readonly HttpClient UpdateCheckClient = CreateUpdateCheckClient();

    private static HttpClient CreateUpdateCheckClient()
    {
        var client = new HttpClient(new HttpClientHandler { UseProxy = true })
        {
            Timeout = TimeSpan.FromSeconds(10)
        };
        client.DefaultRequestHeaders.Add("User-Agent", "GameCrossSave");
        client.DefaultRequestHeaders.Add("Accept", "application/vnd.github+json");
        return client;
    }

    public static void Configure(WebApplication app, IUiHost? uiHost, SessionWatchService sessionWatch)
    {
        // Security middleware:
        // 1. / and /api/local/* are strictly restricted to loopback connections.
        // 2. /api/peer/* (except /api/peer/ping) requires constant-time X-Sync-Token matching PairCode.
        app.Use(async (ctx, next) =>
        {
            var path = ctx.Request.Path.Value ?? "/";

            if (path.Equals("/", StringComparison.Ordinal) ||
                path.Equals("/logo.png", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith("/api/local/", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsLoopbackRequest(ctx.Connection.RemoteIpAddress))
                {
                    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                    await ctx.Response.WriteAsJsonAsync(new { error = "仅允许本机访问本地管理接口" });
                    return;
                }
            }
            else if (path.StartsWith("/api/peer/", StringComparison.OrdinalIgnoreCase))
            {
                var runtimeOptions = ctx.RequestServices.GetRequiredService<RuntimeOptions>();
                ctx.Response.Headers["X-App-Version"] = runtimeOptions.EffectiveVersion;

                if (!path.Equals("/api/peer/ping", StringComparison.OrdinalIgnoreCase))
                {
                    var configStore = ctx.RequestServices.GetRequiredService<ConfigStore>();
                    var pairCode = configStore.GetConfigSnapshot().PairCode;
                    var provided = ctx.Request.Headers["X-Sync-Token"].FirstOrDefault() ?? string.Empty;
                    if (!ConstantTimeEquals(provided, pairCode))
                    {
                        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        await ctx.Response.WriteAsJsonAsync(new { error = "配对码不正确" });
                        return;
                    }

                    var remoteVersion = ctx.Request.Headers["X-App-Version"].FirstOrDefault()?.Trim() ?? string.Empty;
                    if (!string.Equals(remoteVersion, runtimeOptions.EffectiveVersion, StringComparison.OrdinalIgnoreCase))
                    {
                        ctx.Response.StatusCode = StatusCodes.Status426UpgradeRequired;
                        await ctx.Response.WriteAsJsonAsync(new
                        {
                            error = string.IsNullOrWhiteSpace(remoteVersion)
                                ? $"软件版本不兼容（本机 v{runtimeOptions.EffectiveVersion}，对方为旧版本），已禁止传输，请将两台设备升级到相同版本"
                                : $"软件版本不一致（本机 v{runtimeOptions.EffectiveVersion}，对方 v{remoteVersion}），已禁止传输，请将两台设备更新到相同版本",
                            code = "VERSION_MISMATCH",
                            localVersion = runtimeOptions.EffectiveVersion,
                            remoteVersion = string.IsNullOrWhiteSpace(remoteVersion) ? "old" : remoteVersion
                        });
                        return;
                    }
                }
            }

            await next();
        });

        // Embedded single-file web UI
        app.MapGet("/", async ctx =>
        {
            var asm = Assembly.GetExecutingAssembly();
            var resourceName = asm.GetManifestResourceNames()
                .FirstOrDefault(n => n.EndsWith("index.html", StringComparison.OrdinalIgnoreCase));

            if (resourceName is null)
            {
                ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
                await ctx.Response.WriteAsync("Embedded UI not found.");
                return;
            }

            ctx.Response.ContentType = "text/html; charset=utf-8";
            await using var stream = asm.GetManifestResourceStream(resourceName)!;
            await stream.CopyToAsync(ctx.Response.Body);
        });

        app.MapGet("/logo.png", async ctx =>
        {
            var asm = Assembly.GetExecutingAssembly();
            var resourceName = asm.GetManifestResourceNames()
                .FirstOrDefault(n => n.EndsWith("logo.png", StringComparison.OrdinalIgnoreCase));

            if (resourceName is null)
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            ctx.Response.ContentType = "image/png";
            ctx.Response.Headers.CacheControl = "public, max-age=86400";
            await using var stream = asm.GetManifestResourceStream(resourceName)!;
            await stream.CopyToAsync(ctx.Response.Body);
        });

        // ---------------- Local Management APIs ----------------

        app.MapGet("/api/local/status", async (
            ConfigStore configStore,
            SyncService syncService,
            SessionWatchService watcher,
            RuntimeOptions runtimeOptions,
            CancellationToken ct) =>
        {
            var cfg = configStore.GetConfigSnapshot();
            var peers = await syncService.GetPeersAsync(ct);
            return Results.Ok(new
            {
                deviceId = cfg.DeviceId,
                deviceName = cfg.DeviceName,
                port = cfg.Port,
                udpPort = cfg.UdpPort,
                pairCode = cfg.PairCode,
                maxBackupsPerGame = cfg.MaxBackupsPerGame,
                customBackupDir = cfg.CustomBackupDir,
                effectiveBackupDir = configStore.BackupsRootDir,
                dataDir = configStore.DataDir,
                lanIps = DiscoveryService.GetLocalLanIps(),
                manualPeers = cfg.ManualPeers,
                peers,
                changeVersion = watcher.ChangeVersion,
                noticeAcknowledged = cfg.NoticeAcknowledged,
                authorUrl = AuthorHomeUrl,
                appVersion = runtimeOptions.EffectiveVersion
            });
        });

        app.MapPost("/api/local/ack-notice", (ConfigStore configStore) =>
        {
            configStore.AcknowledgeNotice();
            return Results.Ok(new { success = true });
        });

        app.MapPost("/api/local/open-author", () =>
        {
            MainWindow.OpenUrl(AuthorHomeUrl);
            return Results.Ok(new { url = AuthorHomeUrl });
        });

        app.MapPost("/api/local/open-releases", () =>
        {
            MainWindow.OpenUrl(ReleasesPageUrl);
            return Results.Ok(new { url = ReleasesPageUrl });
        });

        app.MapGet("/api/local/check-update", async (RuntimeOptions runtimeOptions, CancellationToken ct) =>
        {
            var currentVer = runtimeOptions.EffectiveVersion;
            try
            {
                using var resp = await UpdateCheckClient.GetAsync(GitHubLatestApiUrl, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    return Results.Ok(new
                    {
                        currentVersion = currentVer,
                        latestVersion = string.Empty,
                        hasUpdate = false,
                        releaseUrl = ReleasesPageUrl,
                        publishedAt = string.Empty,
                        error = $"GitHub API 返回 HTTP {(int)resp.StatusCode}"
                    });
                }

                await using var stream = await resp.Content.ReadAsStreamAsync(ct);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
                var root = doc.RootElement;

                var tag = root.TryGetProperty("tag_name", out var tagProp) ? tagProp.GetString() ?? string.Empty : string.Empty;
                var latestVer = tag.Trim().TrimStart('v', 'V');
                var htmlUrl = root.TryGetProperty("html_url", out var urlProp) ? urlProp.GetString() : null;
                var publishedAt = root.TryGetProperty("published_at", out var pubProp) ? pubProp.GetString() ?? string.Empty : string.Empty;

                return Results.Ok(new
                {
                    currentVersion = currentVer,
                    latestVersion = latestVer,
                    hasUpdate = IsVersionNewer(latestVer, currentVer),
                    releaseUrl = string.IsNullOrWhiteSpace(htmlUrl) ? ReleasesPageUrl : htmlUrl,
                    publishedAt,
                    error = (string?)null
                });
            }
            catch (Exception ex)
            {
                return Results.Ok(new
                {
                    currentVersion = currentVer,
                    latestVersion = string.Empty,
                    hasUpdate = false,
                    releaseUrl = ReleasesPageUrl,
                    publishedAt = string.Empty,
                    error = $"检查更新失败：{ex.Message}"
                });
            }
        });

        app.MapGet("/api/local/history", (ConfigStore configStore) =>
        {
            return Results.Ok(configStore.GetHistory());
        });

        app.MapDelete("/api/local/history", (ConfigStore configStore) =>
        {
            configStore.ClearHistory();
            return Results.Ok(new { success = true });
        });

        app.MapPut("/api/local/settings", (SettingsUpdateDto dto, ConfigStore configStore) =>
        {
            try
            {
                var updated = configStore.UpdateSettings(dto.DeviceName, dto.PairCode, dto.MaxBackupsPerGame, dto.CustomBackupDir);
                return Results.Ok(new
                {
                    deviceName = updated.DeviceName,
                    pairCode = updated.PairCode,
                    maxBackupsPerGame = updated.MaxBackupsPerGame,
                    customBackupDir = updated.CustomBackupDir,
                    effectiveBackupDir = configStore.BackupsRootDir
                });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPost("/api/local/peers/manual", (ManualPeerDto dto, ConfigStore configStore) =>
        {
            try
            {
                var list = configStore.AddManualPeer(dto.HostPort);
                return Results.Ok(new { manualPeers = list });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapDelete("/api/local/peers/manual", (string hostPort, ConfigStore configStore) =>
        {
            var list = configStore.RemoveManualPeer(hostPort);
            return Results.Ok(new { manualPeers = list });
        });

        app.MapGet("/api/local/games", (ConfigStore configStore, SnapshotService snapshotService) =>
        {
            var games = configStore.GetGames().Select(g => new
            {
                game = g,
                snapshot = snapshotService.CaptureSnapshot(g)
            });
            return Results.Ok(games);
        });

        app.MapPost("/api/local/games", (GameEntry dto, ConfigStore configStore, SnapshotService snapshotService, SyncService syncService) =>
        {
            try
            {
                var added = configStore.AddGame(dto);
                syncService.NotifyAllOnlinePeersInBackground("games_updated");
                return Results.Ok(new { game = added, snapshot = snapshotService.CaptureSnapshot(added) });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPut("/api/local/games/{id}", (string id, GameEntry dto, ConfigStore configStore, SnapshotService snapshotService, CoverService coverService, SyncService syncService) =>
        {
            try
            {
                var updated = configStore.UpdateGame(id, dto);
                coverService.RenameCoverIfNeeded(id);
                var refreshed = configStore.FindGameById(id) ?? updated;
                syncService.NotifyAllOnlinePeersInBackground("games_updated");
                return Results.Ok(new { game = refreshed, snapshot = snapshotService.CaptureSnapshot(refreshed) });
            }
            catch (KeyNotFoundException ex)
            {
                return Results.NotFound(new { error = ex.Message });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapDelete("/api/local/games/{id}", (string id, ConfigStore configStore, CoverService coverService, SyncService syncService) =>
        {
            coverService.ClearCover(id);
            if (!configStore.DeleteGame(id))
            {
                return Results.NotFound(new { error = "未找到该游戏配置" });
            }

            syncService.NotifyAllOnlinePeersInBackground("games_updated");
            return Results.Ok(new { success = true });
        });

        app.MapPost("/api/local/pick-image", (PickPathRequest? req) =>
        {
            if (uiHost is null)
            {
                return Results.BadRequest(new { error = "无界面模式不支持系统文件选择框" });
            }

            var initial = string.IsNullOrWhiteSpace(req?.InitialPath) ? string.Empty : PathHelper.ExpandPath(req.InitialPath);
            var selected = uiHost.PickImage(initial);
            if (selected is null)
            {
                return Results.Ok(new { cancelled = true });
            }

            return Results.Ok(new
            {
                cancelled = false,
                path = selected
            });
        });

        app.MapGet("/api/local/games/{id}/cover", (string id, ConfigStore configStore, CoverService coverService) =>
        {
            var game = configStore.FindGameById(id);
            if (game is null)
            {
                return Results.NotFound();
            }

            var cover = coverService.GetCoverFile(game);
            if (cover is null)
            {
                return Results.NotFound();
            }

            return Results.File(cover.Value.FullPath, cover.Value.MimeType);
        });

        app.MapPost("/api/local/games/{id}/cover-from-path", (string id, CoverFromPathDto dto, CoverService coverService) =>
        {
            try
            {
                var (coverFile, coverHash) = coverService.SaveCoverFromFile(id, dto.FilePath);
                return Results.Ok(new { success = true, coverFile, coverHash });
            }
            catch (KeyNotFoundException ex)
            {
                return Results.NotFound(new { error = ex.Message });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPost("/api/local/games/{id}/cover", async (string id, HttpContext ctx, CoverService coverService, CancellationToken ct) =>
        {
            try
            {
                var bytes = await CoverService.ReadBytesLimitedAsync(ctx.Request.Body, CoverService.MaxCoverBytes, ct);
                var ext = CoverService.GetExtensionFromContentType(ctx.Request.ContentType);
                var (coverFile, coverHash) = coverService.SaveCoverFromBytes(id, bytes, ext);
                return Results.Ok(new { success = true, coverFile, coverHash });
            }
            catch (KeyNotFoundException ex)
            {
                return Results.NotFound(new { error = ex.Message });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapDelete("/api/local/games/{id}/cover", (string id, ConfigStore configStore, CoverService coverService) =>
        {
            var game = configStore.FindGameById(id);
            if (game is null)
            {
                return Results.NotFound(new { error = "未找到该游戏配置" });
            }

            coverService.ClearCover(id);
            return Results.Ok(new { success = true });
        });

        app.MapPost("/api/local/games/{id}/open-save-folder", (string id, ConfigStore configStore) =>
        {
            var game = configStore.FindGameById(id);
            if (game is null)
            {
                return Results.NotFound(new { error = "未找到该游戏配置" });
            }

            var resolved = PathHelper.ExpandPath(game.Path);
            if (string.IsNullOrWhiteSpace(resolved))
            {
                return Results.BadRequest(new { error = "未配置存档路径" });
            }

            try
            {
                if (string.Equals(game.Mode, "file", StringComparison.OrdinalIgnoreCase))
                {
                    if (File.Exists(resolved))
                    {
                        Process.Start(new ProcessStartInfo
                        {
                            FileName = "explorer.exe",
                            Arguments = $"/select,\"{resolved}\"",
                            UseShellExecute = true
                        });
                        return Results.Ok(new { path = resolved });
                    }

                    var parent = Path.GetDirectoryName(resolved);
                    if (!string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent))
                    {
                        Process.Start(new ProcessStartInfo
                        {
                            FileName = parent,
                            UseShellExecute = true
                        });
                        return Results.Ok(new { path = parent });
                    }

                    return Results.BadRequest(new { error = $"本机存档路径尚不存在：{resolved}" });
                }

                if (!Directory.Exists(resolved))
                {
                    return Results.BadRequest(new { error = $"本机存档目录尚不存在：{resolved}" });
                }

                Process.Start(new ProcessStartInfo
                {
                    FileName = resolved,
                    UseShellExecute = true
                });
                return Results.Ok(new { path = resolved });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPost("/api/local/sync/covers", async (PeerTargetDto dto, SyncService syncService, CancellationToken ct) =>
        {
            try
            {
                var res = await syncService.SyncCoversAsync(dto.Host.Trim(), dto.Port > 0 ? dto.Port : 19527, ct);
                return Results.Ok(res);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPost("/api/local/pick-folder", (PickPathRequest? req) =>
        {
            if (uiHost is null)
            {
                return Results.BadRequest(new { error = "无界面模式不支持系统文件夹选择框" });
            }

            var initial = string.IsNullOrWhiteSpace(req?.InitialPath) ? string.Empty : PathHelper.ExpandPath(req.InitialPath);
            var selected = uiHost.PickFolder(initial);
            if (selected is null)
            {
                return Results.Ok(new { cancelled = true });
            }

            return Results.Ok(new
            {
                cancelled = false,
                path = selected,
                portablePath = PathHelper.FoldToPortablePath(selected)
            });
        });

        app.MapPost("/api/local/pick-file", (PickPathRequest? req) =>
        {
            if (uiHost is null)
            {
                return Results.BadRequest(new { error = "无界面模式不支持系统文件选择框" });
            }

            var initial = string.IsNullOrWhiteSpace(req?.InitialPath) ? string.Empty : PathHelper.ExpandPath(req.InitialPath);
            var selected = uiHost.PickFile(initial);
            if (selected is null)
            {
                return Results.Ok(new { cancelled = true });
            }

            return Results.Ok(new
            {
                cancelled = false,
                path = selected,
                portablePath = PathHelper.FoldToPortablePath(selected)
            });
        });

        app.MapGet("/api/local/session", async (HttpContext ctx, SessionWatchService watcher) =>
        {
            ctx.Response.Headers.CacheControl = "no-cache";
            ctx.Response.ContentType = "text/event-stream; charset=utf-8";
            var (subId, reader) = watcher.SubscribeEvents();
            watcher.RegisterSession();
            try
            {
                await ctx.Response.WriteAsync(": ok\n\n", ctx.RequestAborted);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                while (!ctx.RequestAborted.IsCancellationRequested)
                {
                    using var pingCts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
                    pingCts.CancelAfter(TimeSpan.FromSeconds(5));
                    try
                    {
                        var reason = await reader.ReadAsync(pingCts.Token);
                        await ctx.Response.WriteAsync($"event: refresh\ndata: {reason}\n\n", ctx.RequestAborted);
                        await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                    }
                    catch (OperationCanceledException) when (!ctx.RequestAborted.IsCancellationRequested)
                    {
                        await ctx.Response.WriteAsync(": ping\n\n", ctx.RequestAborted);
                        await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                watcher.UnsubscribeEvents(subId);
                watcher.UnregisterSession();
            }
        });

        app.MapPost("/api/local/shutdown", (SessionWatchService watcher) =>
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(100);
                if (uiHost is MainWindow mw && !mw.IsDisposed && !mw.FallbackTriggered)
                {
                    mw.RequestClose();
                }
                else if (uiHost is not null && uiHost is not MainWindow)
                {
                    uiHost.RequestClose();
                }
                else
                {
                    watcher.TriggerShutdown();
                }
            });
            return Results.Ok(new { shuttingDown = true });
        });

        app.MapGet("/api/local/compare", async (string host, int? port, SyncService syncService, CancellationToken ct) =>
        {
            try
            {
                var res = await syncService.CompareWithPeerAsync(host.Trim(), port ?? 19527, ct);
                return Results.Ok(res);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPost("/api/local/sync/push", async (SyncTargetDto dto, SyncService syncService, CancellationToken ct) =>
        {
            try
            {
                var res = await syncService.PushGameAsync(dto.Host.Trim(), dto.Port > 0 ? dto.Port : 19527, dto.GameName, ct);
                return Results.Ok(res);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPost("/api/local/sync/pull", async (SyncTargetDto dto, SyncService syncService, CancellationToken ct) =>
        {
            try
            {
                var res = await syncService.PullGameAsync(dto.Host.Trim(), dto.Port > 0 ? dto.Port : 19527, dto.GameName, ct);
                return Results.Ok(res);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPost("/api/local/sync/all", async (PeerTargetDto dto, SyncService syncService, CancellationToken ct) =>
        {
            try
            {
                var res = await syncService.SyncAllAsync(dto.Host.Trim(), dto.Port > 0 ? dto.Port : 19527, ct);
                return Results.Ok(res);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPost("/api/local/import-games", async (PeerTargetDto dto, SyncService syncService, CancellationToken ct) =>
        {
            try
            {
                var host = dto.Host.Trim();
                var port = dto.Port > 0 ? dto.Port : 19527;
                var imported = await syncService.ImportGamesFromPeerAsync(host, port, ct);
                if (imported.Count > 0)
                {
                    await syncService.NotifyPeerChangeAsync(host, port, "pair_updated", ct);
                }
                return Results.Ok(new { importedCount = imported.Count, imported });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPost("/api/local/pair/validate", async (
            PairValidateDto dto,
            ConfigStore configStore,
            SnapshotService snapshotService,
            SyncService syncService,
            CancellationToken ct) =>
        {
            try
            {
                var (_, remoteGame) = await syncService.FindRemoteGameAsync(
                    dto.Host.Trim(),
                    dto.Port > 0 ? dto.Port : 19527,
                    dto.RemoteSyncKey,
                    dto.RemoteGameName,
                    ct);

                PathMatchValidationResult validation;
                if (string.Equals(dto.Action, "merge", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.IsNullOrWhiteSpace(dto.LocalGameId))
                    {
                        return Results.BadRequest(new { error = "请选择要合并的本机游戏" });
                    }

                    var localGame = configStore.FindGameById(dto.LocalGameId);
                    if (localGame is null)
                    {
                        return Results.NotFound(new { error = "未找到指定的本机游戏配置" });
                    }

                    if (!localGame.Mode.Equals(remoteGame.Mode, StringComparison.OrdinalIgnoreCase))
                    {
                        validation = new PathMatchValidationResult
                        {
                            Matched = false,
                            Level = "mismatch",
                            Reason = $"存档模式不匹配：本机「{localGame.Name}」是{(localGame.Mode == "file" ? "单文件" : "文件夹")}模式，而对方「{remoteGame.Name}」是{(remoteGame.Mode == "file" ? "单文件" : "文件夹")}模式，无法合并",
                            ResolvedLocalPath = PathHelper.ExpandPath(localGame.Path),
                            RemoteFileCount = remoteGame.Snapshot.FileCount,
                            RemoteTotalBytes = remoteGame.Snapshot.TotalBytes,
                            RemoteSampleFiles = remoteGame.Snapshot.Files.Select(f => f.RelativePath).Take(6).ToList()
                        };
                    }
                    else
                    {
                        validation = snapshotService.ValidatePathMatch(
                            localGame.Mode,
                            localGame.Path,
                            localGame.IncludePatterns,
                            localGame.ExcludePatterns,
                            remoteGame.Snapshot);
                    }
                }
                else
                {
                    validation = snapshotService.ValidatePathMatch(
                        dto.Mode ?? remoteGame.Mode,
                        dto.LocalPath ?? string.Empty,
                        dto.IncludePatterns ?? remoteGame.IncludePatterns,
                        dto.ExcludePatterns ?? remoteGame.ExcludePatterns,
                        remoteGame.Snapshot);
                }

                return Results.Ok(validation);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPost("/api/local/pair/apply", async (
            PairApplyDto dto,
            ConfigStore configStore,
            SnapshotService snapshotService,
            SyncService syncService,
            CoverService coverService,
            CancellationToken ct) =>
        {
            try
            {
                var host = dto.Host.Trim();
                var port = dto.Port > 0 ? dto.Port : 19527;
                var (_, remoteGame) = await syncService.FindRemoteGameAsync(
                    host,
                    port,
                    dto.RemoteSyncKey,
                    dto.RemoteGameName,
                    ct);

                if (string.IsNullOrWhiteSpace(remoteGame.SyncKey))
                {
                    return Results.BadRequest(new { error = "对方游戏缺少配对标识，请先升级两端软件到最新版本" });
                }

                if (string.Equals(dto.Action, "merge", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.IsNullOrWhiteSpace(dto.LocalGameId))
                    {
                        return Results.BadRequest(new { error = "请选择要合并的本机游戏" });
                    }

                    var localGame = configStore.FindGameById(dto.LocalGameId);
                    if (localGame is null)
                    {
                        return Results.NotFound(new { error = "未找到指定的本机游戏配置" });
                    }

                    if (!localGame.Mode.Equals(remoteGame.Mode, StringComparison.OrdinalIgnoreCase))
                    {
                        var modeErr = $"存档模式不匹配：本机「{localGame.Name}」是{(localGame.Mode == "file" ? "单文件" : "文件夹")}模式，对方是{(remoteGame.Mode == "file" ? "单文件" : "文件夹")}模式，已拦截合并";
                        return Results.BadRequest(new
                        {
                            error = modeErr,
                            validation = new PathMatchValidationResult { Matched = false, Level = "mismatch", Reason = modeErr }
                        });
                    }

                    var validation = snapshotService.ValidatePathMatch(
                        localGame.Mode,
                        localGame.Path,
                        localGame.IncludePatterns,
                        localGame.ExcludePatterns,
                        remoteGame.Snapshot);

                    if (!validation.Matched)
                    {
                        return Results.BadRequest(new { error = validation.Reason, validation });
                    }

                    var merged = configStore.SetGameSyncKey(localGame.Id, remoteGame.SyncKey);
                    if (coverService.GetCoverFile(merged) is null && remoteGame.HasCover)
                    {
                        _ = await syncService.TryPullCoverForGameAsync(host, port, remoteGame.Name, remoteGame.SyncKey, merged.Id, ct);
                    }

                    var refreshed = configStore.FindGameById(merged.Id) ?? merged;
                    await syncService.NotifyPeerChangeAsync(host, port, "pair_updated", ct);
                    return Results.Ok(new { success = true, game = refreshed, validation });
                }
                else
                {
                    var effectiveMode = string.IsNullOrWhiteSpace(dto.Mode) ? remoteGame.Mode : dto.Mode;
                    var effectiveIncludes = dto.IncludePatterns ?? remoteGame.IncludePatterns;
                    var effectiveExcludes = dto.ExcludePatterns ?? remoteGame.ExcludePatterns;

                    var validation = snapshotService.ValidatePathMatch(
                        effectiveMode,
                        dto.LocalPath ?? string.Empty,
                        effectiveIncludes,
                        effectiveExcludes,
                        remoteGame.Snapshot);

                    if (!validation.Matched)
                    {
                        return Results.BadRequest(new { error = validation.Reason, validation });
                    }

                    var added = configStore.AddGame(new GameEntry
                    {
                        SyncKey = remoteGame.SyncKey,
                        Name = string.IsNullOrWhiteSpace(dto.LocalName) ? remoteGame.Name : dto.LocalName.Trim(),
                        Mode = effectiveMode,
                        Path = (dto.LocalPath ?? string.Empty).Trim(),
                        IncludePatterns = effectiveIncludes?.ToList() ?? [],
                        ExcludePatterns = effectiveExcludes?.ToList() ?? ["*.tmp", "*.log", "*.bak", "Thumbs.db", "desktop.ini"],
                        ProcessName = string.IsNullOrWhiteSpace(dto.ProcessName) ? remoteGame.ProcessName : dto.ProcessName.Trim()
                    });

                    if (remoteGame.HasCover)
                    {
                        _ = await syncService.TryPullCoverForGameAsync(host, port, remoteGame.Name, remoteGame.SyncKey, added.Id, ct);
                    }

                    var refreshed = configStore.FindGameById(added.Id) ?? added;
                    await syncService.NotifyPeerChangeAsync(host, port, "pair_updated", ct);
                    return Results.Ok(new { success = true, game = refreshed, validation });
                }
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapGet("/api/local/backups/{gameId}", (string gameId, ConfigStore configStore, BackupService backupService) =>
        {
            var game = configStore.FindGameById(gameId);
            if (game is null)
            {
                return Results.NotFound(new { error = "未找到该游戏配置" });
            }

            return Results.Ok(backupService.ListBackups(game));
        });

        app.MapPost("/api/local/backups/{gameId}/create", async (HttpContext ctx, string gameId, ConfigStore configStore, BackupService backupService) =>
        {
            var game = configStore.FindGameById(gameId);
            if (game is null)
            {
                return Results.NotFound(new { error = "未找到该游戏配置" });
            }

            string? note = null;
            try
            {
                if (ctx.Request.ContentLength is null or > 0)
                {
                    using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
                    var rawBody = await reader.ReadToEndAsync();
                    if (!string.IsNullOrWhiteSpace(rawBody))
                    {
                        var dto = JsonSerializer.Deserialize<CreateBackupDto>(rawBody, new JsonSerializerOptions
                        {
                            PropertyNameCaseInsensitive = true
                        });
                        note = dto?.Note;
                    }
                }
            }
            catch
            {
            }

            try
            {
                var entry = backupService.CreateBackup(game, "manual", note);
                if (entry is null)
                {
                    return Results.BadRequest(new { error = "当前目录没有可备份的存档文件" });
                }

                configStore.AddHistoryEntry(new SyncHistoryEntry
                {
                    GameName = game.Name,
                    Action = "backup",
                    PeerName = "本机",
                    Success = true,
                    Message = string.IsNullOrWhiteSpace(entry.Note) ? "创建手动备份" : $"创建手动备份：{entry.Note}",
                    BackupFile = entry.FileName
                });
                return Results.Ok(entry);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPost("/api/local/backups/{gameId}/restore", async (
            string gameId,
            RestoreBackupDto dto,
            ConfigStore configStore,
            BackupService backupService,
            ArchiveService archiveService,
            SyncService syncService) =>
        {
            var game = configStore.FindGameById(gameId);
            if (game is null)
            {
                return Results.NotFound(new { error = "未找到该游戏配置" });
            }

            try
            {
                var (manifest, preBackupFile) = await backupService.RestoreBackupAsync(game, dto.FileName, archiveService);
                configStore.AddHistoryEntry(new SyncHistoryEntry
                {
                    GameName = game.Name,
                    Action = "restore",
                    PeerName = "本机",
                    Success = true,
                    Message = $"已从备份「{dto.FileName}」还原",
                    BackupFile = preBackupFile ?? string.Empty
                });
                syncService.NotifyAllOnlinePeersInBackground("save_updated");
                return Results.Ok(new { success = true, contentHash = manifest.ContentHash, fileCount = manifest.Files.Count });
            }
            catch (Exception ex)
            {
                configStore.AddHistoryEntry(new SyncHistoryEntry
                {
                    GameName = game.Name,
                    Action = "restore",
                    PeerName = "本机",
                    Success = false,
                    Message = ex.Message
                });
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPost("/api/local/backups/{gameId}/open-folder", (string gameId, ConfigStore configStore, BackupService backupService) =>
        {
            var game = configStore.FindGameById(gameId);
            if (game is null)
            {
                return Results.NotFound(new { error = "未找到该游戏配置" });
            }

            var dir = backupService.GetGameBackupDir(game);
            Directory.CreateDirectory(dir);
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = dir,
                    UseShellExecute = true
                });
                return Results.Ok(new { path = dir });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        // ---------------- LAN Peer APIs ----------------

        app.MapGet("/api/peer/ping", (ConfigStore configStore, RuntimeOptions runtimeOptions) =>
        {
            var cfg = configStore.GetConfigSnapshot();
            return Results.Ok(new PeerOverviewDto
            {
                DeviceId = cfg.DeviceId,
                DeviceName = cfg.DeviceName,
                Port = cfg.Port,
                AppVersion = runtimeOptions.EffectiveVersion,
                UtcNow = DateTime.UtcNow
            });
        });

        app.MapGet("/api/peer/overview", (ConfigStore configStore, SnapshotService snapshotService, CoverService coverService, RuntimeOptions runtimeOptions) =>
        {
            var cfg = configStore.GetConfigSnapshot();
            var games = cfg.Games.Select(g =>
            {
                var hasCover = coverService.GetCoverFile(g) is not null;
                return new PeerGameDto
                {
                    Id = g.Id,
                    SyncKey = g.SyncKey,
                    Name = g.Name,
                    Mode = g.Mode,
                    RawPath = g.Path,
                    IncludePatterns = g.IncludePatterns,
                    ExcludePatterns = g.ExcludePatterns,
                    ProcessName = g.ProcessName,
                    Snapshot = snapshotService.CaptureSnapshot(g),
                    HasCover = hasCover,
                    CoverHash = hasCover ? g.CoverHash : string.Empty
                };
            }).ToList();

            return Results.Ok(new PeerOverviewDto
            {
                DeviceId = cfg.DeviceId,
                DeviceName = cfg.DeviceName,
                Port = cfg.Port,
                AppVersion = runtimeOptions.EffectiveVersion,
                UtcNow = DateTime.UtcNow,
                Games = games
            });
        });

        app.MapGet("/api/peer/games/{name}/download", async (
            string name,
            HttpContext ctx,
            ConfigStore configStore,
            ArchiveService archiveService,
            SnapshotService snapshotService,
            CancellationToken ct) =>
        {
            var decodedName = Uri.UnescapeDataString(name);
            var syncKey = ctx.Request.Headers["X-Game-Sync-Key"].FirstOrDefault();
            var game = configStore.FindGameBySyncKeyOrName(syncKey, decodedName);
            if (game is null)
            {
                return Results.NotFound(new { error = $"本机未配置游戏「{decodedName}」" });
            }

            var cfg = configStore.GetConfigSnapshot();
            var snap = snapshotService.CaptureSnapshot(game);
            var tempZip = await archiveService.PackGameToTempZipAsync(game, cfg, ct);

            ctx.Response.Headers["X-Device-Id"] = cfg.DeviceId;
            ctx.Response.Headers["X-Content-Hash"] = snap.ContentHash;
            ctx.Response.OnCompleted(() =>
            {
                try
                {
                    if (File.Exists(tempZip))
                    {
                        File.Delete(tempZip);
                    }
                }
                catch
                {
                }
                return Task.CompletedTask;
            });

            return Results.File(tempZip, "application/zip", PathHelper.SanitizeFolderName(game.Name) + ".zip");
        });

        app.MapPost("/api/peer/games/{name}/upload", async (
            string name,
            HttpContext ctx,
            ConfigStore configStore,
            ArchiveService archiveService,
            BackupService backupService,
            SnapshotService snapshotService,
            CancellationToken ct) =>
        {
            var decodedName = Uri.UnescapeDataString(name);
            var syncKey = ctx.Request.Headers["X-Game-Sync-Key"].FirstOrDefault();
            var game = configStore.FindGameBySyncKeyOrName(syncKey, decodedName);
            if (game is null)
            {
                return Results.NotFound(new { error = $"本机未配置游戏「{decodedName}」，请先在目标机器配置或导入游戏" });
            }

            if (!string.IsNullOrWhiteSpace(syncKey) &&
                !game.SyncKey.Equals(syncKey, StringComparison.OrdinalIgnoreCase) &&
                string.CompareOrdinal(syncKey, game.SyncKey) < 0)
            {
                try
                {
                    game = configStore.SetGameSyncKey(game.Id, syncKey);
                }
                catch
                {
                }
            }

            try
            {
                var (manifest, preBackupFile) = await archiveService.ApplyArchiveAsync(game, ctx.Request.Body, "pre_receive", backupService, snapshotService, ct);
                var cfg = configStore.GetConfigSnapshot();
                var remoteDeviceId = ctx.Request.Headers["X-Device-Id"].FirstOrDefault();
                if (string.IsNullOrWhiteSpace(remoteDeviceId))
                {
                    remoteDeviceId = manifest.SourceDeviceId;
                }

                if (!string.IsNullOrWhiteSpace(remoteDeviceId))
                {
                    configStore.SetSyncRecord(game.Name, remoteDeviceId, manifest.ContentHash, "receive", game.SyncKey);
                }

                configStore.AddHistoryEntry(new SyncHistoryEntry
                {
                    GameName = game.Name,
                    Action = "receive",
                    PeerName = string.IsNullOrWhiteSpace(manifest.SourceDeviceName) ? (remoteDeviceId ?? "局域网设备") : manifest.SourceDeviceName,
                    Success = true,
                    Message = "已接收对方推送的存档（本机旧存档已自动备份）",
                    BackupFile = preBackupFile ?? string.Empty
                });

                sessionWatch.NotifyDataChanged("save_updated");

                return Results.Ok(new SyncService.UploadAckDto
                {
                    Success = true,
                    DeviceId = cfg.DeviceId,
                    ContentHash = manifest.ContentHash
                });
            }
            catch (Exception ex)
            {
                configStore.AddHistoryEntry(new SyncHistoryEntry
                {
                    GameName = game.Name,
                    Action = "receive",
                    PeerName = "局域网设备",
                    Success = false,
                    Message = ex.Message
                });
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPost("/api/peer/games/{name}/ack-sync", (
            string name,
            HttpContext ctx,
            SyncService.AckSyncRequest dto,
            ConfigStore configStore) =>
        {
            var decodedName = Uri.UnescapeDataString(name);
            var syncKey = !string.IsNullOrWhiteSpace(dto.SyncKey)
                ? dto.SyncKey
                : ctx.Request.Headers["X-Game-Sync-Key"].FirstOrDefault();
            var game = configStore.FindGameBySyncKeyOrName(syncKey, decodedName);
            if (game is null)
            {
                return Results.NotFound(new { error = $"本机未配置游戏「{decodedName}」" });
            }

            if (!string.IsNullOrWhiteSpace(syncKey) &&
                !game.SyncKey.Equals(syncKey, StringComparison.OrdinalIgnoreCase) &&
                string.CompareOrdinal(syncKey, game.SyncKey) < 0)
            {
                try
                {
                    game = configStore.SetGameSyncKey(game.Id, syncKey);
                }
                catch
                {
                }
            }

            if (!string.IsNullOrWhiteSpace(dto.DeviceId) && !string.IsNullOrWhiteSpace(dto.ContentHash))
            {
                configStore.SetSyncRecord(game.Name, dto.DeviceId, dto.ContentHash, dto.Direction, game.SyncKey);
            }

            sessionWatch.NotifyDataChanged("save_updated");
            return Results.Ok(new { success = true });
        });

        app.MapPost("/api/peer/notify-change", async (HttpContext ctx) =>
        {
            var reason = "games_updated";
            try
            {
                if (ctx.Request.ContentLength is null or > 0)
                {
                    using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
                    var body = await reader.ReadToEndAsync();
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        var dto = JsonSerializer.Deserialize<PeerNotifyDto>(body, new JsonSerializerOptions
                        {
                            PropertyNameCaseInsensitive = true
                        });
                        if (!string.IsNullOrWhiteSpace(dto?.Reason))
                        {
                            var normalized = dto.Reason.Trim();
                            if (normalized is "pair_updated" or "games_updated" or "save_updated" or "cover_updated")
                            {
                                reason = normalized;
                            }
                        }
                    }
                }
            }
            catch
            {
            }

            sessionWatch.NotifyDataChanged(reason);
            return Results.Ok(new { success = true });
        });

        app.MapGet("/api/peer/games/{name}/cover", (string name, HttpContext ctx, ConfigStore configStore, CoverService coverService) =>
        {
            var decodedName = Uri.UnescapeDataString(name);
            var syncKey = ctx.Request.Headers["X-Game-Sync-Key"].FirstOrDefault();
            var game = configStore.FindGameBySyncKeyOrName(syncKey, decodedName);
            if (game is null)
            {
                return Results.NotFound(new { error = $"本机未配置游戏「{decodedName}」" });
            }

            var cover = coverService.GetCoverFile(game);
            if (cover is null)
            {
                return Results.NotFound(new { error = "该游戏未设置封面" });
            }

            ctx.Response.Headers["X-Cover-Hash"] = game.CoverHash;
            return Results.File(cover.Value.FullPath, cover.Value.MimeType);
        });

        app.MapPost("/api/peer/games/{name}/cover", async (
            string name,
            HttpContext ctx,
            ConfigStore configStore,
            CoverService coverService,
            CancellationToken ct) =>
        {
            var decodedName = Uri.UnescapeDataString(name);
            var syncKey = ctx.Request.Headers["X-Game-Sync-Key"].FirstOrDefault();
            var game = configStore.FindGameBySyncKeyOrName(syncKey, decodedName);
            if (game is null)
            {
                return Results.NotFound(new { error = $"本机未配置游戏「{decodedName}」，请先导入或添加游戏" });
            }

            try
            {
                var bytes = await CoverService.ReadBytesLimitedAsync(ctx.Request.Body, CoverService.MaxCoverBytes, ct);
                var ext = CoverService.GetExtensionFromContentType(ctx.Request.ContentType);
                var (_, coverHash) = coverService.SaveCoverFromBytes(game.Id, bytes, ext);
                sessionWatch.NotifyDataChanged("cover_updated");
                return Results.Ok(new { success = true, coverHash });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });
    }

    private static bool IsLoopbackRequest(IPAddress? remoteIp)
    {
        if (remoteIp is null)
        {
            return true;
        }

        if (IPAddress.IsLoopback(remoteIp))
        {
            return true;
        }

        if (remoteIp.IsIPv4MappedToIPv6)
        {
            return IPAddress.IsLoopback(remoteIp.MapToIPv4());
        }

        return false;
    }

    private static bool ConstantTimeEquals(string a, string b)
    {
        var bytesA = Encoding.UTF8.GetBytes(a);
        var bytesB = Encoding.UTF8.GetBytes(b);
        return CryptographicOperations.FixedTimeEquals(bytesA, bytesB);
    }

    private static bool IsVersionNewer(string latest, string current)
    {
        var lParts = ParseVersionSegments(latest);
        var cParts = ParseVersionSegments(current);
        var max = Math.Max(lParts.Length, cParts.Length);
        for (var i = 0; i < max; i++)
        {
            var l = i < lParts.Length ? lParts[i] : 0;
            var c = i < cParts.Length ? cParts[i] : 0;
            if (l > c) return true;
            if (l < c) return false;
        }
        return false;
    }

    private static int[] ParseVersionSegments(string version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return [];
        }

        var core = version.Trim().TrimStart('v', 'V').Split('-', '+')[0];
        var parts = core.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var result = new int[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            _ = int.TryParse(parts[i], out result[i]);
        }
        return result;
    }

    public sealed class SettingsUpdateDto
    {
        public string? DeviceName { get; set; }
        public string? PairCode { get; set; }
        public int? MaxBackupsPerGame { get; set; }
        public string? CustomBackupDir { get; set; }
    }

    public sealed class CreateBackupDto
    {
        public string? Note { get; set; }
    }

    public sealed class ManualPeerDto
    {
        public string HostPort { get; set; } = string.Empty;
    }

    public sealed class PickPathRequest
    {
        public string? InitialPath { get; set; }
    }

    public sealed class PeerTargetDto
    {
        public string Host { get; set; } = string.Empty;
        public int Port { get; set; } = 19527;
    }

    public sealed class SyncTargetDto
    {
        public string Host { get; set; } = string.Empty;
        public int Port { get; set; } = 19527;
        public string GameName { get; set; } = string.Empty;
    }

    public sealed class RestoreBackupDto
    {
        public string FileName { get; set; } = string.Empty;
    }

    public sealed class CoverFromPathDto
    {
        public string FilePath { get; set; } = string.Empty;
    }

    public sealed class PairValidateDto
    {
        public string Host { get; set; } = string.Empty;
        public int Port { get; set; } = 19527;
        public string? RemoteSyncKey { get; set; }
        public string? RemoteGameName { get; set; }
        public string Action { get; set; } = "create"; // "create" or "merge"
        public string? LocalGameId { get; set; }
        public string? Mode { get; set; }
        public string? LocalPath { get; set; }
        public List<string>? IncludePatterns { get; set; }
        public List<string>? ExcludePatterns { get; set; }
    }

    public sealed class PeerNotifyDto
    {
        public string? Reason { get; set; }
    }

    public sealed class PairApplyDto
    {
        public string Host { get; set; } = string.Empty;
        public int Port { get; set; } = 19527;
        public string? RemoteSyncKey { get; set; }
        public string? RemoteGameName { get; set; }
        public string Action { get; set; } = "create"; // "create" or "merge"
        public string? LocalGameId { get; set; }
        public string? LocalName { get; set; }
        public string? Mode { get; set; }
        public string? LocalPath { get; set; }
        public List<string>? IncludePatterns { get; set; }
        public List<string>? ExcludePatterns { get; set; }
        public string? ProcessName { get; set; }
    }
}
