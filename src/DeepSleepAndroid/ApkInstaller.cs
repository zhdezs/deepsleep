using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;

namespace DeepSleep.Android;

/// <summary>
/// 把下载好的完整 APK 交给系统安装器。
/// 安卓不允许应用自己静默覆盖安装：必须开一个 PackageInstaller 会话，
/// 由用户在系统弹窗里点「更新」，系统再把旧包替换掉。
/// </summary>
public static class ApkInstaller
{
    /// <summary>安装结果的广播动作（接收器自己用，不需要导出）。</summary>
    public const string ActionInstallResult = "site.liziserver.deepsleep.INSTALL_RESULT";

    public static void Install(Context ctx, string apkPath)
    {
        var file = new Java.IO.File(apkPath);
        if (!file.Exists()) throw new Java.IO.FileNotFoundException("找不到下载好的安装包：" + apkPath);

        var pm = ctx.PackageManager!;

        // Android 8+ 要用户明确允许「安装未知应用」；没允许就直接 commit 会静默失败，
        // 所以先把用户送到那个开关页面，回来再点一次升级即可。
        if (Build.VERSION.SdkInt >= BuildVersionCodes.O && !pm.CanRequestPackageInstalls())
        {
            var settings = new Intent(global::Android.Provider.Settings.ActionManageUnknownAppSources);
            settings.SetData(global::Android.Net.Uri.Parse("package:" + ctx.PackageName));
            settings.AddFlags(ActivityFlags.NewTask);
            ctx.StartActivity(settings);
            throw new InvalidOperationException("请先允许 deepsleep「安装未知应用」，然后回来再点一次「立即升级」。");
        }

        var installer = pm.PackageInstaller!;
        var sessionParams = new PackageInstaller.SessionParams(PackageInstallMode.FullInstall);
        sessionParams.SetAppPackageName(ctx.PackageName!);
        // 有些 ROM 不给大小会直接判定会话无效
        sessionParams.SetSize(file.Length());

        int sessionId = installer.CreateSession(sessionParams);
        var intent = new Intent(ctx, typeof(InstallResultReceiver));
        intent.SetAction(ActionInstallResult);
        var flags = PendingIntentFlags.UpdateCurrent;
        if (Build.VERSION.SdkInt >= BuildVersionCodes.S) flags |= PendingIntentFlags.Mutable;
        var pending = PendingIntent.GetBroadcast(ctx, sessionId, intent, flags)!;

        try
        {
            using var session = installer.OpenSession(sessionId)!;
            using (var input = File.OpenRead(apkPath))
            using (var output = session.OpenWrite("base.apk", 0, file.Length()))
            {
                input.CopyTo(output);
                session.Fsync(output);
            }
            // 注意：commit 在 Session 上（PackageInstaller 本身没有公开的 commit）
            session.Commit(pending.IntentSender!);
        }
        catch
        {
            try { installer.AbandonSession(sessionId); } catch { }
            throw;
        }
    }
}

/// <summary>接系统安装器的结果：成功时进程马上会被替换，这里主要用来把失败原因写进日志。</summary>
[BroadcastReceiver(Enabled = true, Exported = false)]
public class InstallResultReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (intent == null) return;
        int status = intent.GetIntExtra(PackageInstaller.ExtraStatus, -1);
        string message = intent.GetStringExtra(PackageInstaller.ExtraStatusMessage) ?? "";
        global::Android.Util.Log.Info("deepsleep", $"APK 安装结果 status={status} msg={message}");
    }
}
