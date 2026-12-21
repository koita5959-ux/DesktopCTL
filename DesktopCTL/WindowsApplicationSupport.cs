using Microsoft.Win32;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Linq;

namespace DesktopCTL
{
    internal static class LaunchKinds
    {
        public const string Executable = "executable";
        public const string WindowsApp = "windowsApp";

        public static bool IsWindowsApp(ProfileEntry entry)
        {
            return string.Equals(entry.LaunchKind, WindowsApp, StringComparison.OrdinalIgnoreCase) &&
                   !string.IsNullOrWhiteSpace(entry.AppUserModelId);
        }
    }

    internal static class WindowsApplicationSupport
    {
        private const ushort VtLpwstr = 31;
        private const uint ProcessQueryLimitedInformation = 0x1000;
        private const int ErrorInsufficientBuffer = 122;
        private const uint TokenQuery = 0x0008;
        private const int TokenIntegrityLevel = 25;
        private static readonly WindowsAppAdapter[] KnownApps =
        {
            new(
                "Microsoft.ScreenSketch_8wekyb3d8bbwe!App",
                "Microsoft.ScreenSketch_8wekyb3d8bbwe",
                "ApplicationFrameHost",
                title => title.Equals("切り取り & スケッチ", StringComparison.OrdinalIgnoreCase) ||
                         title.Equals("Snip & Sketch", StringComparison.OrdinalIgnoreCase)),
            new(
                "Microsoft.MSPaint_8wekyb3d8bbwe!Microsoft.MSPaint",
                "Microsoft.MSPaint_8wekyb3d8bbwe",
                "ApplicationFrameHost",
                title => title.EndsWith("- \u30DA\u30A4\u30F3\u30C8 3D", StringComparison.OrdinalIgnoreCase) ||
                         title.EndsWith("- Paint 3D", StringComparison.OrdinalIgnoreCase)),
            // \u96FB\u5353\u30FB\u4ED8\u7B8B\u3082\u753B\u9762\u3092ApplicationFrameHost\u304C\u6240\u6709\u3057\u3001\u898B\u51FA\u3057\u306F\u30A2\u30D7\u30EA\u540D\u3060\u3051\u306B\u306A\u308B
            // \uFF082026-09-28\u5B9F\u6A5F\u78BA\u8A8D\uFF1AWindows 10\u3001\u96FB\u5353 CalculatorApp 11.2606\u3001\u4ED8\u7B8B Microsoft.Notes 6.1.4\u3002
            // \u67A0\u306E\u5B50\u30A6\u30A4\u30F3\u30C9\u30A6\u306F\u5404\u30A2\u30D7\u30EA\u306E\u30D7\u30ED\u30BB\u30B9\u3067\u3001\u305D\u306EAppUserModelID\u304C\u4E0B\u8A18\u3068\u4E00\u81F4\uFF09\u3002
            new(
                "Microsoft.WindowsCalculator_8wekyb3d8bbwe!App",
                "Microsoft.WindowsCalculator_8wekyb3d8bbwe",
                "ApplicationFrameHost",
                title => title.Equals("\u96FB\u5353", StringComparison.OrdinalIgnoreCase) ||
                         title.Equals("Calculator", StringComparison.OrdinalIgnoreCase)),
            new(
                "Microsoft.MicrosoftStickyNotes_8wekyb3d8bbwe!App",
                "Microsoft.MicrosoftStickyNotes_8wekyb3d8bbwe",
                "ApplicationFrameHost",
                title => title.Equals("\u4ED8\u7B8B", StringComparison.OrdinalIgnoreCase) ||
                         title.Equals("Sticky Notes", StringComparison.OrdinalIgnoreCase)),
            // クロック・Microsoft Storeも同じ枠に入る（2026-09-29実機確認：Windows 11、
            // クロック Time.exe 11.2607.6、Store WinStore.App 22608.1401.3。子ウインドウのAppUserModelIDが下記と一致）。
            new(
                "Microsoft.WindowsAlarms_8wekyb3d8bbwe!App",
                "Microsoft.WindowsAlarms_8wekyb3d8bbwe",
                "ApplicationFrameHost",
                title => title.Equals("クロック", StringComparison.OrdinalIgnoreCase) ||
                         title.Equals("Clock", StringComparison.OrdinalIgnoreCase)),
            new(
                "Microsoft.WindowsStore_8wekyb3d8bbwe!App",
                "Microsoft.WindowsStore_8wekyb3d8bbwe",
                "ApplicationFrameHost",
                title => title.Equals("Microsoft Store", StringComparison.OrdinalIgnoreCase)),
            new(
                "Microsoft.Copilot_8wekyb3d8bbwe!App",
                "Microsoft.Copilot_8wekyb3d8bbwe",
                "msedge",
                title => title.StartsWith("Copilot", StringComparison.OrdinalIgnoreCase) ||
                         title.Contains("Microsoft Copilot", StringComparison.OrdinalIgnoreCase))
        };

        public static bool IsScreenSketchWindow(string processName, string windowTitle)
        {
            return processName.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase) &&
                   (windowTitle.Equals("切り取り & スケッチ", StringComparison.OrdinalIgnoreCase) ||
                    windowTitle.Equals("Snip & Sketch", StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// ApplicationFrameHostが所有する枠のうち、対応表で起動方法を特定できるWindowsアプリの画面か。
        /// ApplicationFrameHost自体は状況抽出の対象外だが、これに当たる枠だけは対象にする。
        /// </summary>
        public static bool IsKnownFrameHostedWindow(string processName, string windowTitle)
        {
            return processName.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase) &&
                   KnownApps.Any(app => app.Matches(processName, windowTitle));
        }

        public static bool IsPaint3DAppId(string? appUserModelId)
        {
            return string.Equals(
                appUserModelId,
                "Microsoft.MSPaint_8wekyb3d8bbwe!Microsoft.MSPaint",
                StringComparison.OrdinalIgnoreCase);
        }

        private static readonly Guid PropertyStoreInterfaceId = new("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");
        // ウインドウが再起動用に持つ起動コマンド（タスクバーへ留めたときに使われるもの）。
        // Chromium系ブラウザーは、ここへそのウインドウのプロファイル指定を入れている。
        private static readonly PropertyKey RelaunchCommandKey = new(
            new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), 2);

        /// <summary>
        /// ブラウザーのウインドウが持つ再起動用の起動コマンドを、画面に触れずに読む。
        /// Chrome・Edge・Brave・Chromiumはウインドウごとに、そのプロファイルを指定した
        /// 起動コマンドを持つ（2026-09-25実機確認）。Operaは持たず、Vivaldiは識別名だけで起動コマンドを持たない。
        /// </summary>
        // SHGetPropertyStoreForWindow経由のクロスプロセスCOM呼び出しは、相手アプリが
        // 一時的に無応答だとタイムアウトなしで無期限にブロックし得るため、中止を効かせる
        // 共通の時間打ち切り（CaptureTimeout）でくるむ（2026-09-12指摘）。
        // 状況記録・復元の双方から呼ばれる共通処理のため、区分・対象アプリは
        // 呼び出し元から渡してもらう。
        public static string? GetWindowRelaunchCommand(
            IntPtr hWnd,
            string? category = null,
            string? step = null,
            string? targetApp = null)
        {
            // SHGetPropertyStoreForWindow はChromeではSTAから呼ぶ必要がある。CaptureTimeout.Runは
            // Task.Run(MTA)で実行するため、専用STAワーカーで同じ上限時間を守る。
            string? result = null;
            var completed = new ManualResetEventSlim(false);
            var worker = new Thread(() =>
            {
                try
                {
                    result = GetWindowStringProperty(hWnd, RelaunchCommandKey);
                }
                finally
                {
                    completed.Set();
                }
            })
            {
                IsBackground = true,
                Name = "DesktopCTL-WindowProperty"
            };

            try
            {
                worker.SetApartmentState(ApartmentState.STA);
                worker.Start();
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn(
                    $"Window property STA worker could not start hwnd=0x{hWnd.ToInt64():X}: {ex.Message}",
                    category, step, targetApp);
                return null;
            }

            if (!completed.Wait(CaptureTimeout.Default))
            {
                ExecutionLogger.Warn(
                    $"Capture step timed out: WindowsApplicationSupport.GetWindowRelaunchCommand hwnd=0x{hWnd.ToInt64():X}",
                    category, step, targetApp);
                return null;
            }

            return result;
        }

        // Windowsアプリの見分けは、プロセスのAppUserModelIDと見出しの対応表で行う。
        // ウインドウ固有のAppUserModelIDは、受け取り側の宣言誤りでこれまで一度も
        // 読めておらず（2026-09-25実機確認：268ウインドウすべて空）、Windowsアプリの
        // 記録・再現はプロセス側の値だけで確かめられてきた。ウインドウ固有の値へ
        // 広げるのは未確認のため行わない（2026-09-25利用者判断：ブラウザーだけに絞る）。
        public static string? ResolveWindowAppUserModelId(
            IntPtr hWnd,
            int processId,
            string processName,
            string windowTitle)
        {
            string? directId = GetProcessAppUserModelId(processId);
            if (!string.IsNullOrWhiteSpace(directId))
                return directId;

            return KnownApps.FirstOrDefault(app => app.Matches(processName, windowTitle))?.AppUserModelId;
        }

        public static bool WindowMatchesAppUserModelId(
            IntPtr hWnd,
            int processId,
            string processName,
            string windowTitle,
            string expectedAppUserModelId)
        {
            string? directId = GetProcessAppUserModelId(processId);
            if (!string.IsNullOrWhiteSpace(directId))
                return string.Equals(directId, expectedAppUserModelId, StringComparison.OrdinalIgnoreCase);

            var adapter = KnownApps.FirstOrDefault(app => string.Equals(
                app.AppUserModelId,
                expectedAppUserModelId,
                StringComparison.OrdinalIgnoreCase));
            return adapter != null && adapter.Matches(processName, windowTitle);
        }

        public static bool IsPackagedWindowsAppId(string? appUserModelId)
        {
            if (string.IsNullOrWhiteSpace(appUserModelId))
                return false;

            int separatorIndex = appUserModelId.IndexOf('!');
            return separatorIndex > 0 && separatorIndex < appUserModelId.Length - 1;
        }

        public static string? GetPackageFamilyName(string? appUserModelId)
        {
            if (!IsPackagedWindowsAppId(appUserModelId))
                return null;

            string confirmedAppUserModelId = appUserModelId!;
            return confirmedAppUserModelId[..confirmedAppUserModelId.IndexOf('!')];
        }

        /// <summary>
        /// 拡張子のOpenWithProgidsから、指定AppUserModelIDに属しDelegateExecuteを持つ
        /// Windowsアプリ専用ProgIDを取得する。既定アプリは参照しない。
        /// </summary>
        // 状況記録・復元の双方から呼ばれる共通処理のため、区分・対象アプリは
        // 呼び出し元から渡してもらう。
        public static string? ResolveFileAssociationProgId(
            string appUserModelId,
            string? filePath,
            string? category = null,
            string? step = null,
            string? targetApp = null)
        {
            string extension = Path.GetExtension(filePath ?? string.Empty);
            if (string.IsNullOrWhiteSpace(extension))
                return null;

            try
            {
                using var openWithKey = Registry.ClassesRoot.OpenSubKey($@"{extension}\OpenWithProgids");
                if (openWithKey == null)
                    return null;

                foreach (string progId in openWithKey.GetValueNames()
                             .Where(name => name.StartsWith("AppX", StringComparison.OrdinalIgnoreCase)))
                {
                    using var applicationKey = Registry.ClassesRoot.OpenSubKey($@"{progId}\Application");
                    string? registeredAppId = applicationKey?.GetValue("AppUserModelID") as string;
                    if (!string.Equals(registeredAppId, appUserModelId, StringComparison.OrdinalIgnoreCase))
                        continue;

                    using var commandKey = Registry.ClassesRoot.OpenSubKey($@"{progId}\shell\open\command");
                    if (commandKey?.GetValue("DelegateExecute") is string delegateId &&
                        !string.IsNullOrWhiteSpace(delegateId))
                    {
                        return progId;
                    }
                }
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn(
                    $"File association ProgID resolution failed appId=\"{appUserModelId}\" " +
                    $"file=\"{filePath}\" error={ex.Message}",
                    category, step, targetApp);
            }

            return null;
        }

        /// <summary>
        /// 記録済みexeの名前でHKCR\Applications\{exeName}\shell\open\commandを解決し、
        /// %1/%Lをファイルパスへ置換した起動情報（実行ファイル・引数）を返す。
        /// 登録がない、プレースホルダーを含まない、解析に失敗した場合はnullを返し、
        /// 呼び出し側は従来方式（exe+パス単純追加）へフォールバックする。
        /// 「起動コマンドの中身が簡略化されすぎている」問題への対応。
        /// 既定アプリの解決ではなく、記録済みexeそのものの登録コマンドを使うため、
        /// Windowsの既定アプリ設定には依存しない。
        /// </summary>
        public static (string FileName, string Arguments)? ResolveApplicationOpenCommand(
            string exePath, string filePath)
        {
            string exeName = Path.GetFileName(exePath);
            if (string.IsNullOrWhiteSpace(exeName) || string.IsNullOrWhiteSpace(filePath))
                return null;

            try
            {
                using var commandKey = Registry.ClassesRoot.OpenSubKey(
                    $@"Applications\{exeName}\shell\open\command");
                string? template = commandKey?.GetValue(null) as string;
                if (string.IsNullOrWhiteSpace(template))
                    return null;

                bool hasPlaceholder =
                    template.Contains("%1", StringComparison.Ordinal) ||
                    template.Contains("%L", StringComparison.OrdinalIgnoreCase);
                if (!hasPlaceholder)
                    return null;

                string quotedPath = "\"" + filePath.Replace("\"", string.Empty) + "\"";
                string resolved = template
                    .Replace("%1", quotedPath, StringComparison.Ordinal)
                    .Replace("%L", quotedPath, StringComparison.OrdinalIgnoreCase);

                IntPtr argvPtr = CommandLineToArgvW(resolved, out int argc);
                if (argvPtr == IntPtr.Zero || argc == 0)
                    return null;

                try
                {
                    var parts = new string[argc];
                    for (int i = 0; i < argc; i++)
                    {
                        IntPtr strPtr = Marshal.ReadIntPtr(argvPtr, i * IntPtr.Size);
                        parts[i] = Marshal.PtrToStringUni(strPtr) ?? string.Empty;
                    }

                    if (string.IsNullOrWhiteSpace(parts[0]) || !File.Exists(parts[0]))
                        return null;

                    string arguments = string.Join(
                        " ",
                        parts.Skip(1).Select(part => part.Contains(' ') ? $"\"{part}\"" : part));
                    return (parts[0], arguments);
                }
                finally
                {
                    LocalFree(argvPtr);
                }
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn(
                    $"Application open command resolution failed exe=\"{exePath}\" " +
                    $"file=\"{filePath}\" error={ex.Message}",
                    "復元");
                return null;
            }
        }

        /// <summary>
        /// [Photos強化] SEE_MASK_CLASSNAMEで専用ProgIDを明示し、既定アプリを迂回してファイルを開く。
        /// ActivateForFile契約を公開しないFullTrustApplication（現行Photos等）用の起動口。
        /// </summary>
        public static void ActivateForFileAssociation(string filePath, string progId)
        {
            var info = new ShellExecuteInfo
            {
                Size = Marshal.SizeOf<ShellExecuteInfo>(),
                Mask = 0x00000001, // SEE_MASK_CLASSNAME
                Verb = "open",
                File = filePath,
                Show = 1, // SW_SHOWNORMAL
                Class = progId
            };

            if (!ShellExecuteEx(ref info))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }
        /// <summary>
        /// パッケージ化されたWindowsアプリを起動する。
        /// ファイル指定時は実行ファイルへ引数を渡さず、Windowsのファイル関連付け用APIを使う。
        /// [Photos強化] Photos／Paint系は本体・ホスト・補助プロセスがWindows更新で変わり得るため、
        /// 安定したAppUserModelIDとShell Itemを抽出・保存・実行の共通境界とする。
        /// </summary>
        public static uint Activate(string appUserModelId, string? filePath = null)
        {
            if (!IsPackagedWindowsAppId(appUserModelId))
                throw new InvalidOperationException($"WindowsアプリIDが不正です: {appUserModelId}");

            var managerType = Type.GetTypeFromCLSID(
                new Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C"),
                throwOnError: true)!;
            object managerObject = Activator.CreateInstance(managerType)
                ?? throw new InvalidOperationException("Windowsアプリ起動マネージャーを作成できませんでした。");

            try
            {
                var manager = (IApplicationActivationManager)managerObject;
                int result;
                uint processId;
                if (!string.IsNullOrWhiteSpace(filePath) && File.Exists(filePath))
                {
                    result = ActivateForFile(manager, appUserModelId, filePath, out processId);
                }
                else
                {
                    result = manager.ActivateApplication(
                        appUserModelId,
                        string.Empty,
                        ActivateOptions.None,
                        out processId);
                }

                Marshal.ThrowExceptionForHR(result);
                return processId;
            }
            finally
            {
                if (Marshal.IsComObject(managerObject))
                    Marshal.FinalReleaseComObject(managerObject);
            }
        }

        private const string PackagedNotepadFamilyPrefix = "Microsoft.WindowsNotepad_";

        public static bool IsPackagedNotepadId(string? appUserModelId) =>
            IsPackagedWindowsAppId(appUserModelId) &&
            appUserModelId!.StartsWith(PackagedNotepadFamilyPrefix, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// 記録したのが新しいメモ帳（ストアアプリ）か。
        /// アカウントに notepad.exe の起動口（App Execution Alias）がないと、記録の場所は
        /// System32 の notepad.exe になり、そのまま起動すると古いメモ帳が開いて
        /// 「新しいバージョンのメモ帳が利用可能です」と出る（2026-12-21 標準_A 実機、v1.24）。
        /// </summary>
        public static bool IsPackagedNotepad(ProfileEntry entry) =>
            WindowClassifier.IsNotepadProcess(entry.ProcessName) && IsPackagedNotepadId(entry.AppUserModelId);

        /// <summary>
        /// 新しいメモ帳を識別名で起動する。ActivateForFile は最初の起動で不安定なため使わず、
        /// 対象は起動の引数で渡す（2026-12-21確認：メモ帳 11.2609.11.0。空の窓を作ってから
        /// 対象を渡すとその窓に入り、いきなり対象を渡しても1つの窓で開く）。
        /// </summary>
        public static uint ActivatePackagedNotepad(string appUserModelId, string? filePath)
        {
            var managerType = Type.GetTypeFromCLSID(
                new Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C"),
                throwOnError: true)!;
            object managerObject = Activator.CreateInstance(managerType)
                ?? throw new InvalidOperationException("Windowsアプリ起動マネージャーを作成できませんでした。");
            try
            {
                int result = ((IApplicationActivationManager)managerObject).ActivateApplication(
                    appUserModelId,
                    string.IsNullOrWhiteSpace(filePath) ? string.Empty : $"\"{filePath}\"",
                    ActivateOptions.None,
                    out uint processId);
                Marshal.ThrowExceptionForHR(result);
                return processId;
            }
            finally
            {
                if (Marshal.IsComObject(managerObject))
                    Marshal.FinalReleaseComObject(managerObject);
            }
        }

        private static int ActivateForFile(
            IApplicationActivationManager manager,
            string appUserModelId,
            string filePath,
            out uint processId)
        {
            IntPtr shellItem = IntPtr.Zero;
            IntPtr shellItemArray = IntPtr.Zero;
            try
            {
                Guid shellItemId = new("43826D1E-E718-42EE-BC55-A1E261C37BFE");
                int result = SHCreateItemFromParsingName(filePath, IntPtr.Zero, ref shellItemId, out shellItem);
                if (result < 0)
                {
                    processId = 0;
                    return result;
                }

                Guid shellItemArrayId = new("B63EA76D-1F85-456F-A19C-48159EFA858B");
                result = SHCreateShellItemArrayFromShellItem(shellItem, ref shellItemArrayId, out shellItemArray);
                if (result < 0)
                {
                    processId = 0;
                    return result;
                }

                return manager.ActivateForFile(appUserModelId, shellItemArray, "open", out processId);
            }
            finally
            {
                if (shellItemArray != IntPtr.Zero)
                    Marshal.Release(shellItemArray);
                if (shellItem != IntPtr.Zero)
                    Marshal.Release(shellItem);
            }
        }

        private static string? GetWindowStringProperty(IntPtr hWnd, PropertyKey propertyKey)
        {
            IPropertyStore? propertyStore = null;
            try
            {
                Guid interfaceId = PropertyStoreInterfaceId;
                int result = SHGetPropertyStoreForWindow(hWnd, ref interfaceId, out propertyStore);
                if (result < 0 || propertyStore == null)
                    return null;

                var key = propertyKey;
                result = propertyStore.GetValue(ref key, out var value);
                if (result < 0)
                    return null;

                try
                {
                    return value.ValueType == VtLpwstr && value.PointerValue != IntPtr.Zero
                        ? Marshal.PtrToStringUni(value.PointerValue)
                        : null;
                }
                finally
                {
                    PropVariantClear(ref value);
                }
            }
            catch
            {
                return null;
            }
            finally
            {
                if (propertyStore != null && Marshal.IsComObject(propertyStore))
                    Marshal.FinalReleaseComObject(propertyStore);
            }
        }

        /// <summary>
        /// 実行ファイルの場所を、最小限の問い合わせ権限だけで読む。
        /// 管理者として動くアプリ（タスク マネージャー等）は、通常の読み方では拒否されるが、
        /// この読み方なら読める（2026-09-29実機確認：Windows 11、Taskmgr.exe）。
        /// </summary>
        public static string? GetProcessImagePath(int processId)
        {
            IntPtr processHandle = OpenProcess(ProcessQueryLimitedInformation, false, processId);
            if (processHandle == IntPtr.Zero)
                return null;

            try
            {
                var path = new StringBuilder(1024);
                int length = path.Capacity;
                return QueryFullProcessImageName(processHandle, 0, path, ref length)
                    ? path.ToString(0, length)
                    : null;
            }
            catch
            {
                return null;
            }
            finally
            {
                CloseHandle(processHandle);
            }
        }

        /// <summary>
        /// そのプロセスが本アプリより高い権限で動いているか。Windowsは低い権限のプログラムから
        /// 高い権限の窓への位置変更や閉じる指示を拒否する（2026-09-29実機確認：管理者のタスク
        /// マネージャーへの位置変更がアクセス拒否）。判定は権限の高さの比較だけで行い、アプリ名は見ない。
        /// 読み取れない場合は高いとはみなさない。
        /// </summary>
        public static bool IsProcessMorePrivilegedThanCurrent(int processId)
        {
            int? target = GetProcessIntegrityLevel(processId);
            int? current = GetProcessIntegrityLevel(Environment.ProcessId);
            return target.HasValue && current.HasValue && target.Value > current.Value;
        }

        private static int? GetProcessIntegrityLevel(int processId)
        {
            IntPtr processHandle = OpenProcess(ProcessQueryLimitedInformation, false, processId);
            if (processHandle == IntPtr.Zero)
                return null;

            IntPtr tokenHandle = IntPtr.Zero;
            IntPtr buffer = IntPtr.Zero;
            try
            {
                if (!OpenProcessToken(processHandle, TokenQuery, out tokenHandle))
                    return null;

                GetTokenInformation(tokenHandle, TokenIntegrityLevel, IntPtr.Zero, 0, out int length);
                if (length <= 0)
                    return null;

                buffer = Marshal.AllocHGlobal(length);
                if (!GetTokenInformation(tokenHandle, TokenIntegrityLevel, buffer, length, out _))
                    return null;

                IntPtr sid = Marshal.ReadIntPtr(buffer);
                int subAuthorityCount = Marshal.ReadByte(GetSidSubAuthorityCount(sid));
                if (subAuthorityCount == 0)
                    return null;

                return Marshal.ReadInt32(GetSidSubAuthority(sid, (uint)(subAuthorityCount - 1)));
            }
            catch
            {
                return null;
            }
            finally
            {
                if (buffer != IntPtr.Zero)
                    Marshal.FreeHGlobal(buffer);
                if (tokenHandle != IntPtr.Zero)
                    CloseHandle(tokenHandle);
                CloseHandle(processHandle);
            }
        }

        private static string? GetProcessAppUserModelId(int processId)
        {
            IntPtr processHandle = OpenProcess(ProcessQueryLimitedInformation, false, processId);
            if (processHandle == IntPtr.Zero)
                return null;

            try
            {
                uint length = 0;
                int result = GetApplicationUserModelId(processHandle, ref length, null);
                if (result != ErrorInsufficientBuffer || length == 0)
                    return null;

                var value = new StringBuilder((int)length);
                result = GetApplicationUserModelId(processHandle, ref length, value);
                return result == 0 ? value.ToString() : null;
            }
            catch
            {
                return null;
            }
            finally
            {
                CloseHandle(processHandle);
            }
        }

        private sealed record WindowsAppAdapter(
            string AppUserModelId,
            string PackageFamilyName,
            string HostProcessName,
            Func<string, bool> TitleMatcher)
        {
            public bool Matches(string processName, string windowTitle)
            {
                return processName.Equals(HostProcessName, StringComparison.OrdinalIgnoreCase) &&
                       TitleMatcher(windowTitle);
            }
        }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ShellExecuteInfo
        {
            public int Size;
            public uint Mask;
            public IntPtr Window;
            [MarshalAs(UnmanagedType.LPWStr)] public string? Verb;
            [MarshalAs(UnmanagedType.LPWStr)] public string? File;
            [MarshalAs(UnmanagedType.LPWStr)] public string? Parameters;
            [MarshalAs(UnmanagedType.LPWStr)] public string? Directory;
            public int Show;
            public IntPtr Instance;
            public IntPtr IdList;
            [MarshalAs(UnmanagedType.LPWStr)] public string? Class;
            public IntPtr ClassKey;
            public uint HotKey;
            public IntPtr IconOrMonitor;
            public IntPtr Process;
        }
        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct PropertyKey
        {
            public Guid FormatId;
            public uint PropertyId;

            public PropertyKey(Guid formatId, uint propertyId)
            {
                FormatId = formatId;
                PropertyId = propertyId;
            }
        }

        // PROPVARIANTは64ビットで24バイト。大きさを宣言しないと16バイト扱いになり、
        // 値が空で返っていた（2026-09-25実機確認）。
        [StructLayout(LayoutKind.Explicit, Size = 24)]
        private struct PropVariant
        {
            [FieldOffset(0)] public ushort ValueType;
            [FieldOffset(8)] public IntPtr PointerValue;
        }

        [ComImport]
        [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPropertyStore
        {
            [PreserveSig] int GetCount(out uint propertyCount);
            [PreserveSig] int GetAt(uint propertyIndex, out PropertyKey key);
            [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
            [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
            [PreserveSig] int Commit();
        }

        [Flags]
        private enum ActivateOptions
        {
            None = 0
        }

        [ComImport]
        [Guid("2E941141-7F97-4756-BA1D-9DECDE894A3D")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IApplicationActivationManager
        {
            [PreserveSig]
            int ActivateApplication(
                [MarshalAs(UnmanagedType.LPWStr)] string appUserModelId,
                [MarshalAs(UnmanagedType.LPWStr)] string arguments,
                ActivateOptions options,
                out uint processId);

            [PreserveSig]
            int ActivateForFile(
                [MarshalAs(UnmanagedType.LPWStr)] string appUserModelId,
                IntPtr shellItemArray,
                [MarshalAs(UnmanagedType.LPWStr)] string verb,
                out uint processId);

            [PreserveSig]
            int ActivateForProtocol(
                [MarshalAs(UnmanagedType.LPWStr)] string appUserModelId,
                IntPtr shellItemArray,
                out uint processId);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ShellExecuteEx(ref ShellExecuteInfo info);
        [DllImport("shell32.dll")]
        private static extern int SHGetPropertyStoreForWindow(
            IntPtr hWnd,
            ref Guid interfaceId,
            [MarshalAs(UnmanagedType.Interface)] out IPropertyStore? propertyStore);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
        private static extern int SHCreateItemFromParsingName(
            string path,
            IntPtr bindContext,
            ref Guid interfaceId,
            out IntPtr shellItem);

        [DllImport("shell32.dll", PreserveSig = true)]
        private static extern int SHCreateShellItemArrayFromShellItem(
            IntPtr shellItem,
            ref Guid interfaceId,
            out IntPtr shellItemArray);

        [DllImport("ole32.dll")]
        private static extern int PropVariantClear(ref PropVariant value);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetApplicationUserModelId(
            IntPtr processHandle,
            ref uint applicationUserModelIdLength,
            StringBuilder? applicationUserModelId);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetTokenInformation(
            IntPtr tokenHandle,
            int tokenInformationClass,
            IntPtr tokenInformation,
            int tokenInformationLength,
            out int returnLength);

        [DllImport("advapi32.dll")]
        private static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);

        [DllImport("advapi32.dll")]
        private static extern IntPtr GetSidSubAuthority(IntPtr sid, uint subAuthorityIndex);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryFullProcessImageName(
            IntPtr processHandle,
            int flags,
            StringBuilder exeName,
            ref int size);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CommandLineToArgvW(string commandLine, out int argc);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr hMem);
    }
}
