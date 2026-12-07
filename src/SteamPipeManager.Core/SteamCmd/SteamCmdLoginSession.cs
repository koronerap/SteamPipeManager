using System.Diagnostics;
using System.Text;

using SteamPipeManager.Core.Localization;

using SteamPipeManager.Core.Publishing;

namespace SteamPipeManager.Core.SteamCmd;

public enum LoginStage
{
    Starting,
    SigningIn,

    /// <summary>Kullanıcıdan Steam Guard kodu bekleniyor.</summary>
    AwaitingGuardCode,

    /// <summary>Telefondaki Steam uygulamasından onay bekleniyor; yazılacak kod yok.</summary>
    AwaitingMobileConfirmation,

    Succeeded,
    Failed,
    Cancelled,
}

public sealed record LoginProgress(LoginStage Stage, string Message);

public sealed record LoginResult(
    LoginStage Stage,
    string Message,
    ulong? SteamId64 = null,
    LoginFailureReason? Reason = null)
{
    public bool Succeeded => Stage == LoginStage.Succeeded;
}

/// <summary>
/// Girişi tamamen uygulama içinden yürütür — görünür konsol penceresi olmadan.
///
/// Ölçüm sonucu (bkz. docs/M0-FINDINGS.md Bulgu 8): SteamCMD'nin <b>çıktısı</b> pipe'a
/// bağlıyken tamponlanıyor ama <b>girdisi</b> tamponsuz. Şifre istem beklenmeden stdin'e
/// yazıldığında SteamCMD onu ihtiyaç duyduğu anda okuyor. İlerleme yine
/// <c>console_log.txt</c> üzerinden izleniyor.
///
/// Şifre yalnızca bu çağrının süresi boyunca bellekte kalır; diske yazılmaz ve
/// komut satırına konmaz (process listesinde görünürdü).
/// </summary>
public sealed class SteamCmdLoginSession(SteamCmdInstallation installation)
{
    public TimeSpan Timeout { get; set; } = TimeSpan.FromMinutes(3);

    /// <summary>
    /// Giriş kabul edildikten sonra SteamCMD'nin kendi kapanması için tanınan süre.
    /// Oturum token'ı <c>config/config.vdf</c>'e ancak <c>+quit</c> ile düzgün kapanırken
    /// yazılıyor; süreç daha önce öldürülürse sonraki çalıştırma
    /// "Cached credentials not found." deyip yeniden şifre istiyor.
    /// </summary>
    public TimeSpan ShutdownGrace { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Steam Guard kodu istendiğinde çağrılır; null dönerse giriş iptal edilir.</summary>
    public required Func<CancellationToken, Task<string?>> GuardCodeProvider { get; init; }

    public async Task<LoginResult> LoginAsync(
        string username,
        string password,
        IProgress<LoginProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (!installation.Exists)
        {
            return new LoginResult(
                LoginStage.Failed, Loc.T("SteamCmd.NotFoundAt", installation.ExecutablePath));
        }

        var logStart = installation.ResetConsoleLog();
        Directory.CreateDirectory(installation.LogsDirectory);

        var startInfo = new ProcessStartInfo(installation.ExecutablePath, $"+login {username} +quit")
        {
            WorkingDirectory = installation.Directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        installation.Prepare(startInfo);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start SteamCMD.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);

        progress?.Report(new LoginProgress(LoginStage.Starting, Loc.T("Login.Starting")));

        // Şifre istem beklenmeden yazılıyor: istem bize zamanında ulaşmıyor ama
        // SteamCMD ihtiyaç duyduğunda stdin'den okuyor.
        await process.StandardInput.WriteLineAsync(password);
        await process.StandardInput.FlushAsync(timeout.Token);

        // Canlı kaynak platforma göre (bkz. SteamCmdInstallation.LiveOutputIsStandardOutput).
        // stdout okunmazsa pipe dolup süreci bloklayabilir; canlı kaynak değilse boşaltılıyor.
        var stdoutReader = installation.LiveOutputIsStandardOutput
            ? new StreamLineReader(process.StandardOutput)
            : null;
        var drain = stdoutReader is null
            ? process.StandardOutput.ReadToEndAsync(CancellationToken.None)
            : Task.FromResult("");
        var drainError = process.StandardError.ReadToEndAsync(CancellationToken.None);

        var lines = stdoutReader is not null
            ? stdoutReader.ReadLinesAsync(timeout.Token)
            : new LogTail(installation.ConsoleLogPath, TimeSpan.FromMilliseconds(200), logStart)
                .ReadLinesAsync(() => process.HasExited, timeout.Token);

        var result = await WatchAsync(process, username, lines, progress, timeout);

        if (!process.HasExited)
        {
            KillQuietly(process);
        }

        await Task.WhenAll(drain, drainError);
        await process.WaitForExitAsync(CancellationToken.None);

        return result;
    }

    private async Task<LoginResult> WatchAsync(
        Process process,
        string username,
        IAsyncEnumerable<string> lines,
        IProgress<LoginProgress>? progress,
        CancellationTokenSource timeout)
    {
        var parser = new SteamCmdLogParser();
        var guardRequested = false;

        // Giriş kabul edildiğinde hemen dönülmüyor: SteamCMD +quit ile kendisi kapanana
        // kadar okumaya devam ediliyor. Token diske ancak o kapanışta yazılıyor; başarı
        // satırını görünce süreci öldürmek oturumu kaybettiriyordu ve sonraki build
        // "SteamCMD şifre istedi" diye duruyordu.
        LoginResult? accepted = null;

        progress?.Report(new LoginProgress(LoginStage.SigningIn, Loc.T("Login.Connecting")));

        try
        {
            await foreach (var line in lines)
            {
                if (parser.Feed(line) is not { } evt)
                {
                    continue;
                }

                // console_log.txt tüm profiller arasında paylaşılıyor. Silinemediği bir
                // durumda önceki hesabın satırları okunabilir; o satırlara dayanıp
                // yanlış SteamID'yi (ve dolayısıyla yanlış avatarı) profile yazmamak için
                // hesap adı eşleşmeyen giriş olayları atlanıyor.
                if (evt.Username is { Length: > 0 } lineUser &&
                    !lineUser.Equals(username, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                switch (evt.Kind)
                {
                    case SteamCmdEventKind.LoginSucceeded when accepted is null:
                        accepted = new LoginResult(
                            LoginStage.Succeeded,
                            Loc.T("Login.Success"),
                            evt.SteamAccountId is { } account ? SteamIdUtil.ToSteamId64(account) : null);

                        progress?.Report(new LoginProgress(LoginStage.SigningIn, Loc.T("Login.Saving")));

                        // Giriş için tanınan süre artık geçerli değil; kalan iş yalnızca kapanış.
                        timeout.CancelAfter(ShutdownGrace);
                        break;

                    // Birden fazla başarı satırı gelebiliyor ("Logged in OK" hesap numarası
                    // taşımıyor); SteamID sonradan gelen satırdan tamamlanıyor.
                    case SteamCmdEventKind.LoginSucceeded
                        when accepted is { SteamId64: null } && evt.SteamAccountId is { } later:
                        accepted = accepted with { SteamId64 = SteamIdUtil.ToSteamId64(later) };
                        break;

                    // Kabulden sonra gelen bir "...FAILED" satırı (ör. kapanırken bir yan
                    // istek) girişi geri almıyor; yalnızca kapanış bekleniyor.
                    case SteamCmdEventKind.LoginFailed when accepted is null:
                        return new LoginResult(LoginStage.Failed, evt.Message, Reason: evt.FailureReason);

                    case SteamCmdEventKind.NeedsMobileConfirmation:
                        progress?.Report(new LoginProgress(
                            LoginStage.AwaitingMobileConfirmation, evt.Message));
                        break;

                    case SteamCmdEventKind.NeedsGuardCode when !guardRequested:
                        guardRequested = true;

                        progress?.Report(new LoginProgress(
                            LoginStage.AwaitingGuardCode, Loc.T("Login.GuardCode")));

                        var code = await GuardCodeProvider(timeout.Token);

                        if (code is null)
                        {
                            KillQuietly(process);
                            return new LoginResult(LoginStage.Cancelled, Loc.T("Login.Cancelled"));
                        }

                        await process.StandardInput.WriteLineAsync(code);
                        await process.StandardInput.FlushAsync(timeout.Token);

                        progress?.Report(new LoginProgress(LoginStage.SigningIn, Loc.T("Login.CodeSent")));
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            KillQuietly(process);

            return accepted is not null
                ? NotSaved()
                : new LoginResult(LoginStage.Failed, Loc.T("Login.Timeout"));
        }

        if (accepted is not null)
        {
            // Okuyucular iptalde hata atmadan durduğu için kapanış süresinin dolması
            // burada da görülebilir. Süreç kendi kapanmadıysa token yazılmamış olabilir.
            return await ExitedOnItsOwnAsync(process, timeout.Token) ? accepted : NotSaved();
        }

        // Log satırlarından kesin sonuç çıkmadıysa exit code'a bakılır.
        return process.HasExited && process.ExitCode == 0
            ? new LoginResult(LoginStage.Succeeded, Loc.T("Login.Success"))
            : new LoginResult(
                LoginStage.Failed,
                Loc.T("Session.NotVerified", process.HasExited ? process.ExitCode : -1));
    }

    /// <summary>
    /// Steam girişi kabul etti ama SteamCMD oturumu kaydedecek biçimde kapanmadı.
    /// Başarı sayılmıyor: sayılsaydı ilk build yine şifre isteyip dururdu.
    /// </summary>
    private static LoginResult NotSaved() => new(LoginStage.Failed, Loc.T("Login.NotSaved"));

    /// <summary>stdout kapandığı an süreç henüz çıkmamış olabilir; kısa bir bekleme gerekiyor.</summary>
    private static async Task<bool> ExitedOnItsOwnAsync(Process process, CancellationToken ct)
    {
        if (process.HasExited)
        {
            return true;
        }

        try
        {
            await process.WaitForExitAsync(ct);
            return true;
        }
        catch (OperationCanceledException)
        {
            return process.HasExited;
        }
    }

    private static void KillQuietly(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
        }
    }
}
