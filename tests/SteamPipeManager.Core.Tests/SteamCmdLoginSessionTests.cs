using SteamPipeManager.Core.Publishing;
using SteamPipeManager.Core.SteamCmd;

namespace SteamPipeManager.Core.Tests;

/// <summary>
/// Uygulama içi girişin oturumu gerçekten bıraktığını sınar. Sahte steamcmd, gerçeği
/// gibi token'ı yalnızca düzgün kapanırken yazıyor; giriş başarı satırını görür görmez
/// süreci öldürseydi sonraki build "SteamCMD şifre istedi" diye dururdu.
/// </summary>
[Collection("SteamCmd")]
public class SteamCmdLoginSessionTests
{
    private static CancellationToken Timeout(int seconds = 30) =>
        new CancellationTokenSource(TimeSpan.FromSeconds(seconds)).Token;

    private static SteamCmdLoginSession Session(FakeSteamCmd fake) => new(fake.Installation)
    {
        GuardCodeProvider = _ => Task.FromResult<string?>(null),
    };

    [Fact]
    public async Task Before_signing_in_the_session_check_asks_for_a_login()
    {
        using var fake = FakeSteamCmd.Create("login");

        var check = await new SteamCmdSessionService(fake.Installation).CheckAsync("tester", Timeout());

        Assert.Equal(SessionState.LoginRequired, check.State);
    }

    [Fact]
    public async Task Signing_in_leaves_a_session_the_next_run_can_use()
    {
        using var fake = FakeSteamCmd.Create("login");

        var login = await Session(fake).LoginAsync("tester", "secret", ct: Timeout());

        Assert.True(login.Succeeded, login.Message);
        Assert.Equal(SteamIdUtil.ToSteamId64(12345), login.SteamId64);
        Assert.True(File.Exists(fake.Installation.ConfigPath), "SteamCMD oturumu kaydetmeden kapatıldı.");

        var check = await new SteamCmdSessionService(fake.Installation).CheckAsync("tester", Timeout());

        Assert.Equal(SessionState.Active, check.State);
    }

    /// <summary>
    /// SteamCMD kapanmazsa oturum kaydedilmemiş olabilir; bu başarı sayılırsa kullanıcı
    /// ancak build'de şifre istendiğinde fark eder.
    /// </summary>
    [Fact]
    public async Task A_sign_in_that_could_not_be_saved_is_not_reported_as_success()
    {
        using var fake = FakeSteamCmd.Create("login");
        var session = Session(fake);
        session.ShutdownGrace = TimeSpan.FromMilliseconds(200);

        var login = await session.LoginAsync("tester", "secret", ct: Timeout());

        Assert.False(login.Succeeded);
        Assert.False(File.Exists(fake.Installation.ConfigPath));
    }
}
