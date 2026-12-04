using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace GameCrossSave;

public static class ApiEndpoints
{
    private const string AuthorHomeUrl = "https://space.bilibili.com/1736447535";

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
            else if (path.StartsWith("/api/peer/", StringComparison.OrdinalIgnoreCase) &&
                     !path.Equals("/api/peer/ping", StringComparison.OrdinalIgnoreCase))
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
                dataDir = configStore.DataDir,
                lanIps = DiscoveryService.GetLocalLanIps(),
                manualPeers = cfg.ManualPeers,
                peers,
                changeVersion = watcher.ChangeVersion,
                noticeAcknowledged = cfg.NoticeAcknowledged,
                authorUrl = AuthorHomeUrl,
                appVersion = RuntimeOptions.AppVersion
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

        app.MapPut("/api/local/settings", (SettingsUpdateDto dto, ConfigStore configStore) =>
        {
            var updated = configStore.UpdateSettings(dto.DeviceName, dto.PairCode, dto.MaxBackupsPerGame);
            return Results.Ok(new
            {
                deviceName = updated.DeviceName,
                pairCode = updated.PairCode,
                maxBackupsPerGame = updated.MaxBackupsPerGame
            });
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

        app.MapPost("/api/local/games", (GameEntry dto, ConfigStore configStore, SnapshotService snapshotService) =>
        {
            try
            {
                var added = configStore.AddGame(dto);
                return Results.Ok(new { game = added, snapshot = snapshotService.CaptureSnapshot(added) });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPut("/api/local/games/{id}", (string id, GameEntry dto, ConfigStore configStore, SnapshotService snapshotService, CoverService coverService) =>
        {
            try
            {
                var updated = configStore.UpdateGame(id, dto);
                coverService.RenameCoverIfNeeded(id);
                var refreshed = configStore.FindGameById(id) ?? updated;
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

        app.MapDelete("/api/local/games/{id}", (string id, ConfigStore configStore, CoverService coverService) =>
        {
            coverService.ClearCover(id);
            return configStore.DeleteGame(id)
                ? Results.Ok(new { success = true })
                : Results.NotFound(new { error = "未找到该游戏配置" });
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
                var imported = await syncService.ImportGamesFromPeerAsync(dto.Host.Trim(), dto.Port > 0 ? dto.Port : 19527, ct);
                return Results.Ok(new { importedCount = imported.Count, imported });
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

        app.MapPost("/api/local/backups/{gameId}/create", (string gameId, ConfigStore configStore, BackupService backupService) =>
        {
            var game = configStore.FindGameById(gameId);
            if (game is null)
            {
                return Results.NotFound(new { error = "未找到该游戏配置" });
            }

            try
            {
                var entry = backupService.CreateBackup(game, "manual");
                if (entry is null)
                {
                    return Results.BadRequest(new { error = "当前目录没有可备份的存档文件" });
                }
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
            ArchiveService archiveService) =>
        {
            var game = configStore.FindGameById(gameId);
            if (game is null)
            {
                return Results.NotFound(new { error = "未找到该游戏配置" });
            }

            try
            {
                var manifest = await backupService.RestoreBackupAsync(game, dto.FileName, archiveService);
                return Results.Ok(new { success = true, contentHash = manifest.ContentHash, fileCount = manifest.Files.Count });
            }
            catch (Exception ex)
            {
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

        app.MapGet("/api/peer/ping", (ConfigStore configStore) =>
        {
            var cfg = configStore.GetConfigSnapshot();
            return Results.Ok(new PeerOverviewDto
            {
                DeviceId = cfg.DeviceId,
                DeviceName = cfg.DeviceName,
                Port = cfg.Port,
                AppVersion = RuntimeOptions.AppVersion,
                UtcNow = DateTime.UtcNow
            });
        });

        app.MapGet("/api/peer/overview", (ConfigStore configStore, SnapshotService snapshotService, CoverService coverService) =>
        {
            var cfg = configStore.GetConfigSnapshot();
            var games = cfg.Games.Select(g =>
            {
                var hasCover = coverService.GetCoverFile(g) is not null;
                return new PeerGameDto
                {
                    Id = g.Id,
                    Name = g.Name,
                    Mode = g.Mode,
                    RawPath = g.Path,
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
                AppVersion = RuntimeOptions.AppVersion,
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
            var game = configStore.FindGameByName(decodedName);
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
            var game = configStore.FindGameByName(decodedName);
            if (game is null)
            {
                return Results.NotFound(new { error = $"本机未配置游戏「{decodedName}」，请先在目标机器配置或导入游戏" });
            }

            try
            {
                var manifest = await archiveService.ApplyArchiveAsync(game, ctx.Request.Body, "pre_receive", backupService, snapshotService, ct);
                var cfg = configStore.GetConfigSnapshot();
                var remoteDeviceId = ctx.Request.Headers["X-Device-Id"].FirstOrDefault();
                if (string.IsNullOrWhiteSpace(remoteDeviceId))
                {
                    remoteDeviceId = manifest.SourceDeviceId;
                }

                if (!string.IsNullOrWhiteSpace(remoteDeviceId))
                {
                    configStore.SetSyncRecord(game.Name, remoteDeviceId, manifest.ContentHash, "receive");
                }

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
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPost("/api/peer/games/{name}/ack-sync", (
            string name,
            SyncService.AckSyncRequest dto,
            ConfigStore configStore) =>
        {
            var decodedName = Uri.UnescapeDataString(name);
            var game = configStore.FindGameByName(decodedName);
            if (game is null)
            {
                return Results.NotFound(new { error = $"本机未配置游戏「{decodedName}」" });
            }

            if (!string.IsNullOrWhiteSpace(dto.DeviceId) && !string.IsNullOrWhiteSpace(dto.ContentHash))
            {
                configStore.SetSyncRecord(game.Name, dto.DeviceId, dto.ContentHash, dto.Direction);
            }

            return Results.Ok(new { success = true });
        });

        app.MapGet("/api/peer/games/{name}/cover", (string name, HttpContext ctx, ConfigStore configStore, CoverService coverService) =>
        {
            var decodedName = Uri.UnescapeDataString(name);
            var game = configStore.FindGameByName(decodedName);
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
            var game = configStore.FindGameByName(decodedName);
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

    public sealed class SettingsUpdateDto
    {
        public string? DeviceName { get; set; }
        public string? PairCode { get; set; }
        public int? MaxBackupsPerGame { get; set; }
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
}
