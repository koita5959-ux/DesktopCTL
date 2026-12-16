using System.IO;
using System.Text.Json;
using System.Windows.Automation;

namespace DesktopCTL
{
    /// <summary>
    /// Chromeの開いているウィンドウからプロファイルを識別するクラス。
    /// ReDesktop-masterのChromeProfileDetector.cs から移植・改変。
    ///
    /// 識別方法：
    ///  最優先 ウインドウ自身が持つ起動コマンドからプロファイルを読む（GetWindowLoginIdentityFast）
    ///  優先① UIAutomation で「AvatarToolbarButton」（顔アイコン）の Name を読む
    ///         → 現在のウィンドウから直接特定する第一候補
    ///  優先② フォールバック：各プロファイルのセッション情報から対象URLを照合
    /// </summary>
    public static class ChromeProfileDetector
    {
        // ブラウザーのUI Automation上のクラス名は各社の実装変更でずれることがある。
        // 実機確認(2026-09-05、Microsoft Edge)では"EdgeAvatarToolbarButton"に
        // 変わっており、Chromium系共通の旧名"AvatarToolbarButton"だけでは
        // アバターボタンを検出できなくなっていた。両方を候補として扱う。
        private static readonly string[] AvatarButtonClassNames =
        {
            "AvatarToolbarButton",
            "EdgeAvatarToolbarButton"
        };

        private static Condition BuildAvatarButtonCondition()
        {
            var classNameConditions = AvatarButtonClassNames
                .Select(name => (Condition)new PropertyCondition(AutomationElement.ClassNameProperty, name))
                .ToArray();
            return new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                new OrCondition(classNameConditions));
        }

        private static readonly SemaphoreSlim ProfileCaptureGate = new(1, 1);
        private sealed record ChromiumProduct(string[] UserDataPath, string[] ApplicationPath);
        public sealed record WindowProfileIdentity(string? ProfileName, string? ProfileDirectory);
        public sealed record WindowLoginIdentity(string? ProfileDirectory, string? LoginEmail);
        public sealed record LoginStateResult(string State, string Reason);
        public sealed record ProfileCaptureResult(
            string? ProfileDirectory,
            string Method,
            string Status,
            string Reason,
            int CandidateCount = 0,
            int CheckedFileCount = 0,
            int MatchingFileCount = 0,
            int AvatarButtonCount = 0,
            // 1つに決められなかったときの手がかり。候補のメールアドレスが全部同じなら、
            // プロフィールは決めずにアカウントだけを記録するために使う。
            string? AvatarName = null,
            List<string>? CandidateDirectories = null);

        private static ChromiumProduct? GetProduct(string processName) => processName.ToLowerInvariant() switch
        {
            "chrome" => new(["Google", "Chrome", "User Data"], ["Google", "Chrome", "Application"]),
            "msedge" => new(["Microsoft", "Edge", "User Data"], ["Microsoft", "Edge", "Application"]),
            "brave" => new(["BraveSoftware", "Brave-Browser", "User Data"], ["BraveSoftware", "Brave-Browser", "Application"]),
            _ => null
        };

        private static string? GetUserDataDirectory(string processName)
        {
            var product = GetProduct(processName);
            return product == null ? null : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Path.Combine(product.UserDataPath));
        }

        /// <summary>
        /// ChromeのLocal Stateファイルから gaia_name/name → profileDirectory のマップを返す。
        /// 例: { "仕事用" -> "Profile 1", "個人" -> "Default" }
        /// </summary>
        public static Dictionary<string, string> LoadProfileMap(string processName)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var aliasCandidates = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var userDataDirectory = GetUserDataDirectory(processName);
                if (userDataDirectory == null) return result;
                var localStatePath = Path.Combine(userDataDirectory, "Local State");

                if (!File.Exists(localStatePath)) return result;

                var json = File.ReadAllText(localStatePath);
                using var doc = JsonDocument.Parse(json);

                var infoCache = doc.RootElement
                    .GetProperty("profile")
                    .GetProperty("info_cache");

                foreach (var profile in infoCache.EnumerateObject())
                {
                    var dirName = profile.Name;
                    var gaiaName = "";
                    var displayName = "";
                    var userName = "";
                    var shortcutName = "";

                    if (profile.Value.TryGetProperty("gaia_name", out var g))
                        gaiaName = g.GetString() ?? "";
                    if (profile.Value.TryGetProperty("name", out var n))
                        displayName = n.GetString() ?? "";
                    if (profile.Value.TryGetProperty("user_name", out var u))
                        userName = u.GetString() ?? "";
                    if (profile.Value.TryGetProperty("shortcut_name", out var s))
                        shortcutName = s.GetString() ?? "";

                    // Chromeのツールバーは表示名、メールのローカル部、短縮名のいずれかを
                    // 表示するため、Local Stateにある各表記を同じディレクトリへ対応付ける。
                    var aliases = new[]
                    {
                        dirName,
                        gaiaName,
                        displayName,
                        userName,
                        userName.Split('@')[0],
                        shortcutName
                    };
                    foreach (var alias in aliases.Where(value => !string.IsNullOrWhiteSpace(value)))
                    {
                        if (!aliasCandidates.TryGetValue(alias, out var directories))
                        {
                            directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            aliasCandidates[alias] = directories;
                        }
                        directories.Add(dirName);
                    }
                }

                foreach (var candidate in aliasCandidates.Where(pair => pair.Value.Count == 1))
                    result[candidate.Key] = candidate.Value.Single();
            }
            catch { }

            return result;
        }

        /// <summary>
        /// ChromeのLocal Stateから、プロファイルフォルダーごとの実際のログインメール
        /// アドレス(user_name)を返す。アバターボタンの表示名(gaia_name等)はGoogle
        /// アカウント側で自由に変更できる表示ラベルに過ぎず、真のログイン識別子ではない
        /// (2026-09-09実機確認：フォルダーが同じままgaia表示名だけ変わる例を確認)。
        /// この値がその真の識別子。
        /// </summary>
        public static Dictionary<string, string> LoadProfileEmailMap(string processName)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var userDataDirectory = GetUserDataDirectory(processName);
                if (userDataDirectory == null) return result;
                var localStatePath = Path.Combine(userDataDirectory, "Local State");
                if (!File.Exists(localStatePath)) return result;

                var json = File.ReadAllText(localStatePath);
                using var doc = JsonDocument.Parse(json);
                var infoCache = doc.RootElement.GetProperty("profile").GetProperty("info_cache");

                foreach (var profile in infoCache.EnumerateObject())
                {
                    if (profile.Value.TryGetProperty("user_name", out var u))
                    {
                        var email = u.GetString();
                        if (!string.IsNullOrWhiteSpace(email))
                            result[profile.Name] = email;
                    }
                }
            }
            catch { }
            return result;
        }

        /// <summary>
        /// ウインドウ自身が持つ起動コマンドとLocal Stateだけで、そのウインドウの実ログインメールを
        /// 高速に特定する。特定できない場合はnullを返し、呼び出し側は既存の手段へフォールバックする。
        /// </summary>
        public static string? TryGetRealLoginEmailFast(
            IntPtr hwnd, int processId, string processName, string? category = null, string? step = null)
        {
            return GetWindowLoginIdentityFast(hwnd, processId, processName, category, step).LoginEmail;
        }

        /// <summary>
        /// ウインドウが再起動用に持つ起動コマンドから、画面を操作せずにそのウインドウの
        /// プロファイルフォルダーを特定し、Local Stateから実ログインメールアドレスを引く。
        /// Chromium系ブラウザーはプロファイルが違ってもウインドウが1つのプロセスに同居するため、
        /// プロセスの起動情報ではウインドウごとのプロファイルが分からない。ウインドウ自身が
        /// 名乗る値をキーにすれば、表示名が重なっていても迷わない（2026-09-25実機：koita8484の
        /// 表示名が2件あり画面からは決められなかったが、ウインドウからは一意に取れた）。
        /// Chrome・Edge・Braveで取得を確認（2026-09-25）。取れないブラウザーやウインドウは
        /// 空を返し、呼び出し側が画面の読み取りへ回す。
        /// ログインしていないプロファイルでも、プロファイルフォルダーだけは返す。
        /// 状況記録・復元の双方から呼ばれるため、区分は呼び出し元から渡してもらう。
        /// </summary>
        public static WindowLoginIdentity GetWindowLoginIdentityFast(
            IntPtr hwnd,
            int processId,
            string processName,
            string? category = null,
            string? step = null)
        {
            var userDataDirectory = GetUserDataDirectory(processName);
            if (userDataDirectory == null)
                return new(null, null);

            var relaunchCommand = WindowsApplicationSupport.GetWindowRelaunchCommand(
                hwnd, category, step, processName);
            var directory = ExtractProfileDirectoryFromCommandLine(relaunchCommand);
            var executablePath = ExtractExecutablePathFromCommandLine(relaunchCommand);

            // 同じ実行ファイル名でも別の保存場所を使う配布版（Chromium等）の起動コマンドを、
            // 標準の保存場所のプロファイルと取り違えない。フォルダーの実在も確かめ、
            // 中身が消えて一覧に名前だけ残った項目を選ばない。
            string? rejectReason =
                string.IsNullOrWhiteSpace(relaunchCommand) ? "no-relaunch-command" :
                string.IsNullOrWhiteSpace(directory) ? "no-profile-directory" :
                directory.IndexOfAny(['\\', '/']) >= 0 || directory.Contains("..") ? "invalid-profile-directory" :
                executablePath == null || !UsesStandardProfileStore(processName, executablePath) ? "non-standard-executable" :
                !Directory.Exists(Path.Combine(userDataDirectory, directory)) ? "profile-directory-missing" :
                null;
            if (rejectReason != null)
            {
                ExecutionLogger.Info(
                    $"Browser window profile unavailable from window property hwnd=0x{hwnd.ToInt64():X} " +
                    $"process={processName} reason={rejectReason} command=\"{relaunchCommand ?? ""}\"",
                    category, step, processName);
                return new(null, null);
            }

            string resolvedDirectory = directory!;
            var emailMap = LoadProfileEmailMap(processName);
            string? email = emailMap.TryGetValue(resolvedDirectory, out var value) ? value : null;
            ExecutionLogger.Info(
                $"Browser window profile resolved from window property hwnd=0x{hwnd.ToInt64():X} " +
                $"process={processName} profile={resolvedDirectory} email={email ?? ""}",
                category, step, processName);
            return new(resolvedDirectory, email);
        }

        internal static string? ExtractProfileDirectoryFromCommandLine(string? commandLine)
        {
            if (string.IsNullOrWhiteSpace(commandLine))
                return null;

            var match = System.Text.RegularExpressions.Regex.Match(
                commandLine,
                @"--profile-directory=(?:""([^""]+)""|([^\s]+))",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            if (!match.Success)
                return null;

            return !string.IsNullOrWhiteSpace(match.Groups[1].Value)
                ? match.Groups[1].Value
                : match.Groups[2].Value;
        }

        private static string? ExtractExecutablePathFromCommandLine(string? commandLine)
        {
            if (string.IsNullOrWhiteSpace(commandLine))
                return null;

            var trimmed = commandLine.TrimStart();
            if (trimmed.StartsWith('"'))
            {
                int end = trimmed.IndexOf('"', 1);
                return end > 1 ? trimmed[1..end] : null;
            }

            int space = trimmed.IndexOf(' ');
            return space > 0 ? trimmed[..space] : trimmed;
        }

        /// <summary>
        /// 保存済みプロファイルフォルダーに対応する実ログインメールアドレスを返す。
        /// フォルダー名はメールアドレスを取得するためだけに使い、アカウント一致の条件にはしない。
        /// </summary>
        public static string? GetLoginEmail(string processName, string? profileDirectory)
        {
            if (string.IsNullOrWhiteSpace(profileDirectory))
                return null;

            var emailMap = LoadProfileEmailMap(processName);
            return emailMap.TryGetValue(profileDirectory, out var email) ? email : null;
        }
        /// <summary>
        /// プロフィールを1つに決められなかったとき、候補のメールアドレスが全部同じなら
        /// それを返す。候補はアカウント表示ボタンの名前に当てはまるプロフィールを優先し、
        /// 無ければ直近のページ一覧で見つかったプロフィールを使う。プロフィールは選ばない。
        /// （2026-09-24実機：koita8484のプロフィールが2つあり、どちらか決められず
        /// アカウントまで空になっていた。アカウントはメールアドレスで決まっていた。）
        /// </summary>
        public static (string Email, List<string> Directories)? GetSharedLoginEmail(
            string processName, string? avatarName, IEnumerable<string>? sessionCandidates)
        {
            var emailMap = LoadProfileEmailMap(processName);
            if (emailMap.Count == 0)
                return null;

            var candidates = GetProfileDirectoriesByAlias(processName, avatarName);
            if (candidates.Count == 0 && sessionCandidates != null)
                candidates = sessionCandidates.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (candidates.Count == 0)
                return null;

            var emails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var directory in candidates)
            {
                if (!emailMap.TryGetValue(directory, out var email))
                    return null;
                emails.Add(email.Trim());
            }
            return emails.Count == 1 ? (emails.Single(), candidates) : null;
        }

        private static List<string> GetProfileDirectoriesByAlias(string processName, string? alias)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(alias))
                return result;
            try
            {
                var userDataDirectory = GetUserDataDirectory(processName);
                if (userDataDirectory == null) return result;
                var localStatePath = Path.Combine(userDataDirectory, "Local State");
                if (!File.Exists(localStatePath)) return result;

                using var doc = JsonDocument.Parse(File.ReadAllText(localStatePath));
                var infoCache = doc.RootElement.GetProperty("profile").GetProperty("info_cache");
                foreach (var profile in infoCache.EnumerateObject())
                {
                    string Read(string key) =>
                        profile.Value.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
                            ? value.GetString() ?? ""
                            : "";
                    var userName = Read("user_name");
                    // LoadProfileMapと同じ表記の範囲で、ボタン名の照合と同じく部分一致まで見る。
                    var aliases = new[]
                    {
                        profile.Name, Read("gaia_name"), Read("name"), userName,
                        userName.Split('@')[0], Read("shortcut_name")
                    };
                    var name = alias.Trim();
                    if (aliases.Any(value => !string.IsNullOrWhiteSpace(value) &&
                                             (value.Contains(name, StringComparison.OrdinalIgnoreCase) ||
                                              name.Contains(value, StringComparison.OrdinalIgnoreCase))))
                        result.Add(profile.Name);
                }
            }
            catch { }
            return result;
        }

        public static bool UsesStandardProfileStore(string processName, string processPath)
        {
            if (string.IsNullOrWhiteSpace(processPath))
                return false;

            var product = GetProduct(processName);
            if (product == null)
                return false;

            var roots = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            };

            string fullProcessPath;
            try
            {
                fullProcessPath = Path.GetFullPath(processPath);
            }
            catch
            {
                return false;
            }

            foreach (var root in roots.Where(value => !string.IsNullOrWhiteSpace(value)))
            {
                var applicationRoot = Path.Combine(root, Path.Combine(product.ApplicationPath));
                if (fullProcessPath.StartsWith(
                        applicationRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                        StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        public static string? GetAccountName(string processName, string? profileDirectory)
        {
            if (string.IsNullOrWhiteSpace(profileDirectory))
                return null;

            try
            {
                var userDataDirectory = GetUserDataDirectory(processName);
                if (userDataDirectory == null) return null;
                var localStatePath = Path.Combine(userDataDirectory, "Local State");

                if (!File.Exists(localStatePath))
                    return null;

                using var doc = JsonDocument.Parse(File.ReadAllText(localStatePath));
                var infoCache = doc.RootElement
                    .GetProperty("profile")
                    .GetProperty("info_cache");
                if (!infoCache.TryGetProperty(profileDirectory, out var profile))
                    return null;

                if (profile.TryGetProperty("user_name", out var userNameElement))
                {
                    var userName = userNameElement.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(userName))
                    {
                        int at = userName.IndexOf('@');
                        return at > 0 ? userName[..at] : userName;
                    }
                }

                if (profile.TryGetProperty("gaia_name", out var gaiaNameElement))
                {
                    var gaiaName = gaiaNameElement.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(gaiaName))
                        return gaiaName;
                }

                if (profile.TryGetProperty("name", out var displayNameElement))
                {
                    var displayName = displayNameElement.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(displayName))
                        return displayName;
                }
            }
            catch { }

            return profileDirectory;
        }

        public static LoginStateResult GetLoginState(string processName, string? profileDirectory)
        {
            const string signedIn = "signed-in";
            const string signedOut = "signed-out";
            const string unknown = "unknown";

            if (string.IsNullOrWhiteSpace(profileDirectory))
                return new(unknown, "profile-directory-missing");

            try
            {
                var userDataDirectory = GetUserDataDirectory(processName);
                if (userDataDirectory == null)
                    return new(unknown, "unsupported-browser");

                var localStatePath = Path.Combine(userDataDirectory, "Local State");
                if (!File.Exists(localStatePath))
                    return new(unknown, "local-state-missing");

                using var doc = JsonDocument.Parse(File.ReadAllText(localStatePath));
                var infoCache = doc.RootElement
                    .GetProperty("profile")
                    .GetProperty("info_cache");
                if (!infoCache.TryGetProperty(profileDirectory, out var profile))
                {
                    // ゲストの窓はChromium共通の「Guest Profile」で動き、登録一覧には載らない。
                    // ゲストはログインできないため、判定不可でなく未ログインと確定する
                    // （2026-09-29実機：Edgeのゲストの窓が判定不可と表示されていた）。
                    if (profileDirectory.Equals("Guest Profile", StringComparison.OrdinalIgnoreCase))
                        return new(signedOut, "guest-profile");
                    return new(unknown, "profile-not-found");
                }

                // アカウントがログイン済みとして登録されていれば、下のEdgeの印より優先する。
                // Edgeのボタンにはログイン状態が出ず画面では判断できないうえ、この印は
                // ログイン中のプロフィールにも付いていた（2026-09-24実機：m_house_03で
                // ログイン中なのに印が1で、未ログインと判定していた）。
                if (profile.TryGetProperty("is_consented_primary_account", out var consentedElement) &&
                    consentedElement.ValueKind == JsonValueKind.True &&
                    profile.TryGetProperty("user_name", out var consentedUserName) &&
                    consentedUserName.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(consentedUserName.GetString()))
                {
                    return new(signedIn, "consented-primary-account");
                }

                if (processName.Equals("msedge", StringComparison.OrdinalIgnoreCase) &&
                    profile.TryGetProperty("edge_non_signin_profile_type", out var nonSigninType) &&
                    nonSigninType.ValueKind == JsonValueKind.Number &&
                    nonSigninType.TryGetInt32(out int nonSigninProfileType) &&
                    nonSigninProfileType != 0)
                {
                    return new(signedOut, $"edge-non-signin-profile-type:{nonSigninProfileType}");
                }

                if (!profile.TryGetProperty("user_name", out var userNameElement))
                    return new(unknown, "user-name-missing");

                var userName = userNameElement.GetString()?.Trim() ?? string.Empty;
                return string.IsNullOrWhiteSpace(userName)
                    ? new(signedOut, "user-name-empty")
                    : new(signedIn, "user-name-present");
            }
            catch (Exception ex)
            {
                return new(unknown, $"exception:{ex.GetType().Name}");
            }
        }

        public static string? GetProfileDirectoryFromCurrentSession(string processName, string? target)
        {
            return GetProfileDirectoryFromCurrentSessionDetailed(processName, target).ProfileDirectory;
        }

        // 状況記録・復元の双方から呼ばれる共通処理のため、区分・対象アプリは
        // 呼び出し元から渡してもらう。
        public static ProfileCaptureResult GetProfileDirectoryFromExpandedWindowDetailed(
            IntPtr hwnd,
            Dictionary<string, string> profileMap,
            int windowCount,
            CancellationToken cancellationToken = default,
            string? category = null,
            string? step = null,
            string? targetApp = null)
        {
            if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd))
                return new(null, "ui-automation-expanded", "unresolved", "window-invalid");

            var placement = new NativeMethods.WINDOWPLACEMENT
            {
                length = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.WINDOWPLACEMENT>()
            };
            if (!NativeMethods.GetWindowPlacement(hwnd, ref placement))
                return new(null, "ui-automation-expanded", "unresolved", "window-placement-unavailable");

            if (placement.showCmd != NativeMethods.SW_SHOWNORMAL)
                return new(null, "ui-automation-expanded", "unresolved", "window-not-normal");

            if (!NativeMethods.GetWindowRect(hwnd, out NativeMethods.RECT originalRect))
                return new(null, "ui-automation-expanded", "unresolved", "window-bounds-unavailable");

            int originalWidth = originalRect.Right - originalRect.Left;
            if (originalWidth <= 0)
                return new(null, "ui-automation-expanded", "unresolved", "window-width-invalid");

            try
            {
                var workArea = System.Windows.Forms.Screen.FromHandle(hwnd).WorkingArea;
                int preferredWidth = Math.Max(originalWidth, 1280);
                int maximumWidth = Math.Max(originalWidth, workArea.Width - 40);
                int expandedWidth = Math.Min(preferredWidth, maximumWidth);
                if (expandedWidth <= originalWidth)
                {
                    // 拡大の必要/余地がない場合でも、起動直後でUI Automationツリーが
                    // まだ描画し切れていないことがあるため、拡大時と同じ遅延後の
                    // 再検出だけは行う(ウィンドウは動かさない)。
                    Task.Delay(300, cancellationToken).GetAwaiter().GetResult();
                    var retryResult = GetProfileDirectoryFromHwndDetailed(
                        hwnd,
                        profileMap,
                        windowCount,
                        targetApp ?? string.Empty,
                        cancellationToken);
                    return retryResult with
                    {
                        Method = "ui-automation-expanded",
                        Reason = "no-resize-needed-" + retryResult.Reason
                    };
                }

                int expandedX = Math.Max(workArea.Left, Math.Min(originalRect.Left, workArea.Right - expandedWidth));
                bool moved = NativeMethods.SetWindowPos(
                    hwnd,
                    NativeMethods.HWND_TOP,
                    expandedX,
                    originalRect.Top,
                    expandedWidth,
                    originalRect.Bottom - originalRect.Top,
                    NativeMethods.SWP_NOACTIVATE |
                    NativeMethods.SWP_NOZORDER |
                    NativeMethods.SWP_NOOWNERZORDER);
                if (!moved)
                    return new(null, "ui-automation-expanded", "unresolved", "temporary-resize-failed");

                ExecutionLogger.Info(
                    $"Browser profile temporary resize hwnd=0x{hwnd.ToInt64():X} " +
                    $"originalWidth={originalWidth} expandedWidth={expandedWidth}",
                    category, step, targetApp);
                Task.Delay(300, cancellationToken).GetAwaiter().GetResult();
                var result = GetProfileDirectoryFromHwndDetailed(
                    hwnd,
                    profileMap,
                    windowCount,
                    targetApp ?? string.Empty,
                    cancellationToken);
                return result with
                {
                    Method = "ui-automation-expanded",
                    Reason = "temporary-expand-" + result.Reason
                };
            }
            catch (Exception ex)
            {
                return new(null, "ui-automation-expanded", "unresolved", $"exception:{ex.GetType().Name}");
            }
            finally
            {
                bool restored = NativeMethods.SetWindowPos(
                    hwnd,
                    NativeMethods.HWND_TOP,
                    originalRect.Left,
                    originalRect.Top,
                    originalRect.Right - originalRect.Left,
                    originalRect.Bottom - originalRect.Top,
                    NativeMethods.SWP_NOACTIVATE |
                    NativeMethods.SWP_NOZORDER |
                    NativeMethods.SWP_NOOWNERZORDER);
                ExecutionLogger.Info(
                    $"Browser profile temporary resize restore hwnd=0x{hwnd.ToInt64():X} result={restored}",
                    category, step, targetApp);
            }
        }

        public static ProfileCaptureResult GetProfileDirectoryFromCurrentSessionDetailed(
            string processName,
            string? target)
        {
            if (string.IsNullOrWhiteSpace(target))
                return new(null, "current-session", "unresolved", "target-empty");

            var userDataDirectory = GetUserDataDirectory(processName);
            if (userDataDirectory == null)
                return new(null, "current-session", "unresolved", "unsupported-browser");

            var targets = new HashSet<string>(StringComparer.Ordinal) { target };
            if (Uri.TryCreate(target, UriKind.Absolute, out var uri))
            {
                targets.Add(uri.AbsoluteUri);
                if (!string.IsNullOrEmpty(uri.Fragment))
                {
                    var withoutFragment = new UriBuilder(uri) { Fragment = string.Empty }.Uri;
                    targets.Add(withoutFragment.AbsoluteUri);
                }
            }

            var matches = new List<string>();
            int checkedFileCount = 0;
            int matchingFileCount = 0;
            try
            {
                var localStatePath = Path.Combine(userDataDirectory, "Local State");
                if (!File.Exists(localStatePath))
                    return new(null, "current-session", "unresolved", "local-state-missing");

                using var doc = JsonDocument.Parse(File.ReadAllText(localStatePath));
                var infoCache = doc.RootElement.GetProperty("profile").GetProperty("info_cache");
                foreach (var profile in infoCache.EnumerateObject())
                {
                    var sessionsDirectory = Path.Combine(userDataDirectory, profile.Name, "Sessions");
                    if (!Directory.Exists(sessionsDirectory)) continue;
                    var sessionFiles = Directory.EnumerateFiles(sessionsDirectory, "Session_*")
                        .Concat(Directory.EnumerateFiles(sessionsDirectory, "Tabs_*"))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .Select(path => new FileInfo(path))
                        .Where(file => file.Length > 0)
                        .OrderByDescending(file => file.LastWriteTimeUtc);

                    bool profileMatched = false;
                    foreach (var sessionFile in sessionFiles)
                    {
                        checkedFileCount++;
                        if (!targets.Any(value => FileContainsText(sessionFile.FullName, value)))
                            continue;

                        matchingFileCount++;
                        profileMatched = true;
                    }

                    if (profileMatched)
                        matches.Add(profile.Name);
                }
            }
            catch (Exception ex)
            {
                return new(
                    null,
                    "current-session",
                    "unresolved",
                    $"exception:{ex.GetType().Name}",
                    matches.Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                    checkedFileCount,
                    matchingFileCount);
            }

            var distinctMatches = matches.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (distinctMatches.Count == 1)
            {
                return new(
                    distinctMatches[0],
                    "current-session",
                    "resolved",
                    "unique-profile-match",
                    distinctMatches.Count,
                    checkedFileCount,
                    matchingFileCount);
            }

            return new(
                null,
                "current-session",
                "unresolved",
                distinctMatches.Count == 0 ? "no-session-target-match" : "multiple-profile-matches",
                distinctMatches.Count,
                checkedFileCount,
                matchingFileCount,
                CandidateDirectories: distinctMatches);
        }

        private static bool FileContainsText(string path, string value)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length <= 0 || stream.Length > int.MaxValue) return false;
                var data = new byte[(int)stream.Length];
                int offset = 0;
                while (offset < data.Length)
                {
                    int read = stream.Read(data, offset, data.Length - offset);
                    if (read == 0) break;
                    offset += read;
                }
                var expected = System.Text.Encoding.UTF8.GetBytes(value);
                return expected.Length > 0 && expected.Length <= offset && data.AsSpan(0, offset).IndexOf(expected) >= 0;
            }
            catch { return false; }
        }

        /// <summary>
        /// 指定HWNDのChromeウィンドウからプロファイルディレクトリ名を取得する。
        /// UIAutomation で「AvatarToolbarButton」のボタン名（アカウント表示名）を読み取り、
        /// Local Stateのプロファイルマップと照合する。
        /// 取得できない場合は null を返す。
        /// </summary>
        public static string? GetProfileDirectoryFromHwnd(
            IntPtr hwnd, Dictionary<string, string> profileMap, int windowCount, string processName,
            CancellationToken cancellationToken = default)
        {
            return GetProfileDirectoryFromHwndDetailed(hwnd, profileMap, windowCount, processName, cancellationToken)
                .ProfileDirectory;
        }

        public static ProfileCaptureResult GetProfileDirectoryFromHwndDetailed(
            IntPtr hwnd,
            Dictionary<string, string> profileMap,
            int windowCount,
            string processName,
            CancellationToken cancellationToken = default)
        {
            ProfileCaptureGate.Wait(cancellationToken);
            try
            {
                var result = TabConsolidator.RunProbeProcess<ProfileCaptureResult>(
                    TabProbeWorker.ModeChromeProfile, hwnd, processName, null,
                    "ChromeProfileDetector.GetProfileDirectoryFromHwnd", null, null);
                return result ?? new(
                    null,
                    "ui-automation",
                    "unresolved",
                    "timeout-or-exception");
            }
            finally
            {
                ProfileCaptureGate.Release();
            }
        }

        public static WindowProfileIdentity GetProfileIdentityFromHwnd(
            IntPtr hwnd,
            Dictionary<string, string> profileMap)
        {
            try
            {
                var element = AutomationElement.FromHandle(hwnd);
                var avatarButtons = element.FindAll(TreeScope.Descendants, BuildAvatarButtonCondition());

                foreach (AutomationElement btn in avatarButtons)
                {
                    string name = btn.Current.Name?.Trim() ?? string.Empty;
                    if (string.IsNullOrEmpty(name))
                        continue;

                    if (profileMap.TryGetValue(name, out string? directory))
                        return new WindowProfileIdentity(name, directory);

                    foreach (var pair in profileMap)
                    {
                        if (pair.Key.Contains(name, StringComparison.OrdinalIgnoreCase) ||
                            name.Contains(pair.Key, StringComparison.OrdinalIgnoreCase))
                            return new WindowProfileIdentity(pair.Key, pair.Value);
                    }

                    return new WindowProfileIdentity(name, null);
                }
            }
            catch { }

            return new WindowProfileIdentity(null, null);
        }

        // 子プロセス（TabProbeWorker）から呼ばれる、タイムアウト保護なしの生の読み取り処理。
        // プロファイルマップは引数で受け渡すには大きすぎるため、子プロセス側で読み直す。
        internal static ProfileCaptureResult ProbeProfileDirectory(IntPtr hwnd, string processName) =>
            GetProfileDirectoryFromHwndCore(hwnd, LoadProfileMap(processName));

        private static ProfileCaptureResult GetProfileDirectoryFromHwndCore(
            IntPtr hwnd,
            Dictionary<string, string> profileMap)
        {
            try
            {
                var element = AutomationElement.FromHandle(hwnd);
                if (element == null)
                    return new(null, "ui-automation", "unresolved", "window-element-missing");

                // ReDesktopオリジナルと同じ: Descendants で AvatarToolbarButton を直接検索
                var avatarButtons = element.FindAll(TreeScope.Descendants, BuildAvatarButtonCondition());
                if (avatarButtons.Count == 0)
                    return new(null, "ui-automation", "unresolved", "avatar-button-not-found");

                int emptyNameCount = 0;
                string? firstAvatarName = null;
                foreach (AutomationElement btn in avatarButtons)
                {
                    var name = btn.Current.Name;
                    if (string.IsNullOrEmpty(name))
                    {
                        emptyNameCount++;
                        continue;
                    }
                    firstAvatarName ??= name;

                    // 完全一致
                    if (profileMap.TryGetValue(name, out var dir))
                        return new(dir, "ui-automation", "resolved", "avatar-name-exact-match", 1, 0, 0, avatarButtons.Count);

                    // 部分一致
                    foreach (var kvp in profileMap)
                    {
                        if (kvp.Key.Contains(name, StringComparison.OrdinalIgnoreCase) ||
                            name.Contains(kvp.Key, StringComparison.OrdinalIgnoreCase))
                            return new(kvp.Value, "ui-automation", "resolved", "avatar-name-partial-match", 1, 0, 0, avatarButtons.Count);
                    }
                }

                return new(
                    null,
                    "ui-automation",
                    "unresolved",
                    emptyNameCount == avatarButtons.Count ? "avatar-name-empty" : "avatar-name-not-mapped",
                    0,
                    0,
                    0,
                    avatarButtons.Count,
                    AvatarName: firstAvatarName);
            }
            catch (Exception ex)
            {
                return new(null, "ui-automation", "unresolved", $"exception:{ex.GetType().Name}");
            }
        }
    }
}
