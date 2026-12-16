using System.Reflection;
using System.Runtime.InteropServices;

namespace DesktopCTL
{
    internal static class LegacyBrowserUrlCapturer
    {
        private const uint ObjIdClient = 0xFFFFFFFC;
        private const int ChildIdSelf = 0;
        private const int RoleSystemText = 0x2A;
        private const int RoleSystemComboBox = 0x2E;
        private const int MaxElements = 256;
        private const int MaxDepth = 8;

        private static readonly Guid IidAccessible = new("618736E0-3C3D-11CF-810C-00AA00389B71");

        [DllImport("oleacc.dll")]
        private static extern int AccessibleObjectFromWindow(
            IntPtr hWnd,
            uint objectId,
            ref Guid interfaceId,
            [MarshalAs(UnmanagedType.Interface)] out object accessibleObject);

        [DllImport("oleacc.dll")]
        private static extern int AccessibleChildren(
            [MarshalAs(UnmanagedType.Interface)] object container,
            int childStart,
            int childCount,
            [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] object[] children,
            out int obtained);

        public static string? GetUrl(IntPtr hWnd)
        {
            object? root = null;
            try
            {
                Guid iid = IidAccessible;
                if (AccessibleObjectFromWindow(hWnd, ObjIdClient, ref iid, out root) < 0 || root is null)
                    return null;

                int visited = 0;
                return FindUrl(root, ChildIdSelf, 0, ref visited);
            }
            catch
            {
                return null;
            }
            finally
            {
                if (root is not null && Marshal.IsComObject(root))
                    Marshal.FinalReleaseComObject(root);
            }
        }

        private static string? FindUrl(object accessible, int childId, int depth, ref int visited)
        {
            if (depth > MaxDepth || ++visited > MaxElements)
                return null;

            string name = GetProperty(accessible, "accName", childId)?.ToString() ?? string.Empty;
            string value = GetProperty(accessible, "accValue", childId)?.ToString() ?? string.Empty;
            int role = ConvertToInt(GetProperty(accessible, "accRole", childId));

            if ((role == RoleSystemText || role == RoleSystemComboBox) &&
                LooksLikeAddressBar(name, value))
                return value.Trim();

            object node = accessible;
            bool releaseNode = false;
            if (childId != ChildIdSelf)
            {
                object? childObject = GetProperty(accessible, "accChild", childId);
                if (childObject is null || !Marshal.IsComObject(childObject))
                    return null;
                node = childObject;
                releaseNode = true;
            }

            try
            {
                int childCount = ConvertToInt(GetProperty(node, "accChildCount"));
                if (childCount <= 0)
                    return null;

                var children = new object[childCount];
                if (AccessibleChildren(node, 0, childCount, children, out int obtained) < 0)
                    return null;

                for (int i = 0; i < obtained; i++)
                {
                    object child = children[i];
                    string? result;
                    if (child is int id)
                    {
                        result = FindUrl(node, id, depth + 1, ref visited);
                    }
                    else if (child is not null && Marshal.IsComObject(child))
                    {
                        result = FindUrl(child, ChildIdSelf, depth + 1, ref visited);
                        Marshal.FinalReleaseComObject(child);
                    }
                    else
                    {
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(result))
                        return result;
                }

                return null;
            }
            finally
            {
                if (releaseNode)
                    Marshal.FinalReleaseComObject(node);
            }
        }

        private static object? GetProperty(object accessible, string propertyName, params object[]? arguments)
        {
            try
            {
                return accessible.GetType().InvokeMember(
                    propertyName,
                    BindingFlags.GetProperty,
                    null,
                    accessible,
                    arguments);
            }
            catch
            {
                return null;
            }
        }

        private static int ConvertToInt(object? value)
        {
            try { return Convert.ToInt32(value); }
            catch { return 0; }
        }

        private static bool LooksLikeAddressBar(string name, string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return false;

            bool addressName =
                name.Contains("address", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("URL", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("search", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("location", StringComparison.OrdinalIgnoreCase);

            bool urlValue =
                value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                value.StartsWith("file://", StringComparison.OrdinalIgnoreCase) ||
                Uri.CheckHostName(value.Split('/')[0].Split(':')[0]) != UriHostNameType.Unknown;

            bool explicitUrl = value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                               value.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
            return urlValue && (addressName || explicitUrl);
        }
    }
}
