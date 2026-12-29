using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using Microsoft.Win32;

namespace DesktopCTL
{
    /// <summary>
    /// 実行中のMicrosoft Officeアプリから、対象ウィンドウで開いている
    /// ローカル文書の完全パスを取得する。
    ///
    /// MS Officeは別々のアプリの集まりで、文書の答え方がアプリごとに違う。
    /// 1つのやり方で全アプリをまとめて扱わず、実機で確かめた答え方をそれぞれ受け止める
    /// （2026-10-01 Office 2019 / Windows 11で確認）。
    /// - Word・Excel：開いている文書が完全パスで登録され、文書の窓が識別番号を答える。
    ///   識別番号で対象ウィンドウと直接突き合わせる（2026-09-20 Excel 別プロセス4文書で実機確認）。
    /// - PowerPoint：文書は完全パスで登録されるが、窓の識別番号を答えない（全文書で空）。
    ///   窓の見出し名を答えるため、同じ見出しのウィンドウが1つに決まるときだけ採る。
    /// - Publisher：文書が登録されず、アプリ全体の登録だけがある。アプリから文書一覧をたどる。
    /// - Access：文書一覧を持たず、1つの窓が1つのデータベースを開く。題名はデータベースが自由に変えられ、
    ///   ファイル名が出ないことがある。アプリに、開いているデータベースの場所と窓の識別番号を聞く
    ///   （2026-12-29 Office 2019 / Windows 11で確認）。
    /// どのアプリも、文書をどう開いたか（起動時の指定か、アプリの中から開いたか）で
    /// 結果が変わらないよう、アプリが答える文書一覧だけで決める。
    /// </summary>
    internal static class MicrosoftOfficeDocumentCapturer
    {
        [DllImport("ole32.dll", PreserveSig = true)]
        private static extern int GetRunningObjectTable(int reserved, out IRunningObjectTable rot);

        [DllImport("ole32.dll", PreserveSig = true)]
        private static extern int CreateBindCtx(int reserved, out IBindCtx bindCtx);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr GetAncestor(IntPtr hWnd, uint flags);

        private const uint GA_ROOT = 2;

        public static bool IsSupportedProcess(string processName) =>
            processName.ToLowerInvariant() is "winword" or "excel" or "powerpnt" or "mspub" or "msaccess";

        /// <summary>
        /// アプリ全体の登録名。文書が個別に登録されないアプリ（Publisher）でも、
        /// ここから文書一覧をたどれる。登録の識別子はインストール先の登録情報から読む。
        /// </summary>
        private static string? GetApplicationRegistrationName(string processName)
        {
            string? progId = processName.ToLowerInvariant() switch
            {
                "winword" => "Word.Application",
                "excel" => "Excel.Application",
                "powerpnt" => "PowerPoint.Application",
                "mspub" => "Publisher.Application",
                "msaccess" => "Access.Application",
                _ => null
            };
            if (progId is null)
                return null;

            try
            {
                using var key = Registry.ClassesRoot.OpenSubKey($@"{progId}\CLSID");
                string? clsid = key?.GetValue(null) as string;
                return string.IsNullOrWhiteSpace(clsid) ? null : "!" + clsid;
            }
            catch
            {
                return null;
            }
        }

        public static string? GetDocumentPath(
            string processName, IntPtr hWnd, string windowTitle, int windowCount,
            CancellationToken cancellationToken = default)
        {
            if (!IsSupportedProcess(processName))
                return null;

            return CaptureTimeout.Run(
                $"MicrosoftOfficeDocumentCapturer.GetDocumentPath({processName})",
                () => GetDocumentPathCore(processName, hWnd, windowTitle),
                CaptureTimeout.TimeoutFor(windowCount),
                cancellationToken,
                "状況記録", "5", processName);
        }

        /// <summary>
        /// 識別番号の一致は、それだけで確定する。見出しの一致は、全文書を見終えた後で
        /// 候補が1つに決まるときだけ採る。
        /// </summary>
        private sealed class MatchState
        {
            public string? HandleMatch;
            public readonly HashSet<string> CaptionMatches = new(StringComparer.OrdinalIgnoreCase);
        }

        private static string? GetDocumentPathCore(string processName, IntPtr hWnd, string windowTitle)
        {
            IBindCtx? bindContext = null;
            IRunningObjectTable? runningObjects = null;
            IEnumMoniker? monikers = null;
            var state = new MatchState();
            string? applicationRegistration = GetApplicationRegistrationName(processName);

            try
            {
                if (GetRunningObjectTable(0, out runningObjects) < 0 || runningObjects is null)
                    return null;
                if (CreateBindCtx(0, out bindContext) < 0 || bindContext is null)
                    return null;

                runningObjects.EnumRunning(out monikers);
                if (monikers is null)
                    return null;

                monikers.Reset();
                var current = new IMoniker[1];
                while (state.HandleMatch is null && monikers.Next(1, current, IntPtr.Zero) == 0)
                {
                    IMoniker moniker = current[0];
                    try
                    {
                        InspectRegistration(
                            runningObjects, bindContext, moniker, applicationRegistration,
                            hWnd, windowTitle, state);
                    }
                    finally
                    {
                        ReleaseComObject(moniker);
                    }
                }
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn(
                    $"Microsoft Office document path取得失敗 process={processName} title=\"{windowTitle}\": {ex.Message}",
                    "状況記録", "5", processName);
            }
            finally
            {
                ReleaseComObject(monikers);
                ReleaseComObject(bindContext);
                ReleaseComObject(runningObjects);
            }

            if (state.HandleMatch is not null)
                return state.HandleMatch;

            if (state.CaptionMatches.Count == 1)
            {
                string path = state.CaptionMatches.First();
                ExecutionLogger.Info(
                    $"Office document matched by window caption process={processName} hwnd=0x{hWnd.ToInt64():X} " +
                    $"target=\"{path}\" title=\"{windowTitle}\"",
                    "状況記録", "5", processName);
                return path;
            }

            if (state.CaptionMatches.Count > 1)
            {
                ExecutionLogger.Warn(
                    $"Office document caption ambiguous; not adopted process={processName} hwnd=0x{hWnd.ToInt64():X} " +
                    $"candidates=[{string.Join(", ", state.CaptionMatches)}] title=\"{windowTitle}\"",
                    "状況記録", "5", processName);
            }

            return null;
        }

        /// <summary>
        /// 実行中オブジェクト表の1件を調べる。文書の登録ならその文書を、
        /// 対象アプリ全体の登録ならそのアプリが開いている全文書を照合する。
        /// それ以外の登録へは接続しない。
        /// </summary>
        private static void InspectRegistration(
            IRunningObjectTable runningObjects, IBindCtx bindContext, IMoniker moniker,
            string? applicationRegistration, IntPtr hWnd, string windowTitle, MatchState state)
        {
            string registeredName;
            try
            {
                moniker.GetDisplayName(bindContext, null, out registeredName);
            }
            catch
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(registeredName))
                return;

            bool isDocumentRegistration =
                Path.IsPathFullyQualified(registeredName) && File.Exists(registeredName);
            bool isApplicationRegistration =
                applicationRegistration is not null &&
                registeredName.Equals(applicationRegistration, StringComparison.OrdinalIgnoreCase);
            if (!isDocumentRegistration && !isApplicationRegistration)
                return;

            object? registered = null;
            object? documents = null;
            try
            {
                if (runningObjects.GetObject(moniker, out registered) < 0 || registered is null)
                    return;

                // Access は、文書の登録でもアプリ全体の登録でも、アプリそのものが返る。
                if (TryInvoke(registered, "hWndAccessApp") is { } accessHandle)
                {
                    InspectAccess(registered, accessHandle, hWnd, state);
                    return;
                }

                if (isDocumentRegistration)
                {
                    InspectDocument(registered, registeredName, hWnd, windowTitle, state);
                    return;
                }

                documents = TryGetProperty(registered, "Documents") ??
                            TryGetProperty(registered, "Workbooks") ??
                            TryGetProperty(registered, "Presentations");
                if (documents is null)
                    return;

                int count = Convert.ToInt32(TryGetProperty(documents, "Count") ?? 0);
                for (int index = 1; index <= count && state.HandleMatch is null; index++)
                {
                    object? document = null;
                    try
                    {
                        document = TryInvoke(documents, "Item", index);
                        if (document is not null)
                            InspectDocument(document, null, hWnd, windowTitle, state);
                    }
                    finally
                    {
                        ReleaseComObject(document);
                    }
                }
            }
            catch
            {
                // 1件の読み取り失敗で全体を止めない。
            }
            finally
            {
                ReleaseComObject(documents);
                ReleaseComObject(registered);
            }
        }

        /// <summary>Access が開いているデータベースの場所。開いていなければ、場所は空で返る。</summary>
        private static void InspectAccess(object application, object accessHandle, IntPtr hWnd, MatchState state)
        {
            if (!IsSameWindow(new IntPtr(Convert.ToInt64(accessHandle)), hWnd))
                return;

            object? project = null;
            try
            {
                project = TryGetProperty(application, "CurrentProject");
                string path = project is null ? string.Empty : Convert.ToString(TryGetProperty(project, "FullName")) ?? string.Empty;
                if (Path.IsPathFullyQualified(path) && File.Exists(path))
                    state.HandleMatch = Path.GetFullPath(path);
            }
            finally
            {
                ReleaseComObject(project);
            }
        }

        /// <summary>
        /// 1つの文書が持つ窓を、対象ウィンドウと照合する。窓が識別番号を答えれば
        /// それで判定し、答えなければ窓の見出し名で候補に加える。
        /// </summary>
        private static void InspectDocument(
            object document, string? registeredName, IntPtr hWnd, string windowTitle, MatchState state)
        {
            string? path = GetDocumentFullPath(document, registeredName);
            if (path is null)
                return; // 未保存の文書は場所を持たない。

            object? windows = null;
            try
            {
                windows = TryGetProperty(document, "Windows");
                if (windows is not null)
                {
                    int count = Convert.ToInt32(TryGetProperty(windows, "Count") ?? 0);
                    for (int index = 1; index <= count && state.HandleMatch is null; index++)
                    {
                        object? window = null;
                        try
                        {
                            window = TryInvoke(windows, "Item", index);
                            if (window is not null)
                                InspectWindow(window, document, path, hWnd, windowTitle, state);
                        }
                        finally
                        {
                            ReleaseComObject(window);
                        }
                    }
                    return;
                }

                // 窓の一覧を持たない文書（Publisher）は、文書の窓1つを見る。
                object? activeWindow = TryGetProperty(document, "ActiveWindow");
                try
                {
                    InspectWindow(activeWindow, document, path, hWnd, windowTitle, state);
                }
                finally
                {
                    ReleaseComObject(activeWindow);
                }
            }
            finally
            {
                ReleaseComObject(windows);
            }
        }

        private static void InspectWindow(
            object? window, object document, string path, IntPtr hWnd, string windowTitle, MatchState state)
        {
            object? handleValue = window is null
                ? null
                : TryGetProperty(window, "Hwnd") ?? TryGetProperty(window, "HWND");
            if (handleValue is not null)
            {
                long handle = Convert.ToInt64(handleValue);
                if (handle != 0)
                {
                    if (IsSameWindow(new IntPtr(handle), hWnd))
                        state.HandleMatch = path;
                    return;
                }
            }

            string caption = (window is null ? null : Convert.ToString(TryGetProperty(window, "Caption"))) ??
                             Convert.ToString(TryGetProperty(document, "Name")) ??
                             string.Empty;
            if (TitleMatchesCaption(windowTitle, caption))
                state.CaptionMatches.Add(path);
        }

        /// <summary>
        /// 見出しが窓の見出し名そのものか、「見出し名 - アプリ名」の形ならtrue。
        /// 見出し名を含むだけの別文書（「A.pptx - コピー.pptx」等）とは一致させない。
        /// </summary>
        private static bool TitleMatchesCaption(string windowTitle, string caption)
        {
            if (string.IsNullOrWhiteSpace(windowTitle) || string.IsNullOrWhiteSpace(caption))
                return false;

            string title = windowTitle.Trim();
            caption = caption.Trim();
            if (title.Equals(caption, StringComparison.OrdinalIgnoreCase))
                return true;

            int separator = title.LastIndexOf(" - ", StringComparison.Ordinal);
            return separator > 0 &&
                   title.Substring(0, separator).TrimEnd().Equals(caption, StringComparison.OrdinalIgnoreCase);
        }

        private static string? GetDocumentFullPath(object document, string? registeredName)
        {
            string fullName = Convert.ToString(TryGetProperty(document, "FullName")) ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(fullName) &&
                Path.IsPathFullyQualified(fullName) &&
                File.Exists(fullName))
            {
                return Path.GetFullPath(fullName);
            }

            return registeredName is null ? null : Path.GetFullPath(registeredName);
        }

        /// <summary>
        /// 文書のウィンドウが、問い合わせ対象のウィンドウ本体か、その中の窓ならtrue。
        /// </summary>
        private static bool IsSameWindow(IntPtr documentHandle, IntPtr hWnd)
        {
            if (documentHandle == IntPtr.Zero || hWnd == IntPtr.Zero)
                return false;
            if (documentHandle == hWnd)
                return true;

            IntPtr root = GetAncestor(documentHandle, GA_ROOT);
            return root != IntPtr.Zero && root == hWnd;
        }

        private static object? TryGetProperty(object target, string name)
        {
            try
            {
                return target.GetType().InvokeMember(
                    name,
                    BindingFlags.GetProperty | BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase,
                    null, target, null);
            }
            catch
            {
                return null;
            }
        }

        private static object? TryInvoke(object target, string name, params object[] arguments)
        {
            try
            {
                return target.GetType().InvokeMember(
                    name,
                    BindingFlags.InvokeMethod | BindingFlags.GetProperty |
                    BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase,
                    null, target, arguments);
            }
            catch
            {
                return null;
            }
        }

        private static void ReleaseComObject(object? target)
        {
            if (target is not null && Marshal.IsComObject(target))
            {
                try { Marshal.FinalReleaseComObject(target); }
                catch { }
            }
        }
    }
}
