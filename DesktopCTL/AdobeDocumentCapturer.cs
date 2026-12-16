using System.Runtime.InteropServices;

namespace DesktopCTL
{
    internal static class AdobeDocumentCapturer
    {
        [DllImport("ole32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
        private static extern int CLSIDFromProgID(string progId, out Guid clsid);

        [DllImport("oleaut32.dll", PreserveSig = true)]
        private static extern int GetActiveObject(
            ref Guid clsid,
            IntPtr reserved,
            [MarshalAs(UnmanagedType.IUnknown)] out object activeObject);

        public static string? GetActiveDocumentPath(string processName, string windowTitle, int windowCount, CancellationToken cancellationToken = default)
        {
            return CaptureTimeout.Run(
                $"AdobeDocumentCapturer.GetActiveDocumentPath({processName})",
                () => GetActiveDocumentPathCore(processName, windowTitle),
                CaptureTimeout.TimeoutFor(windowCount),
                cancellationToken,
                "状況記録", "5", processName);
        }

        private static string? GetActiveDocumentPathCore(string processName, string windowTitle)
        {
            string? progId = processName.ToLowerInvariant() switch
            {
                "photoshop" => "Photoshop.Application",
                "illustrator" => "Illustrator.Application",
                _ => null
            };

            if (progId is null)
                return null;

            object? application = null;
            object? document = null;

            try
            {
                int clsidResult = CLSIDFromProgID(progId, out Guid clsid);
                if (clsidResult < 0)
                    return null;

                int activeObjectResult = GetActiveObject(ref clsid, IntPtr.Zero, out application);
                if (activeObjectResult < 0 || application is null)
                    return null;

                dynamic adobeApplication = application;
                document = adobeApplication.ActiveDocument;
                if (document is null)
                    return null;

                dynamic activeDocument = document;
                string documentName = Convert.ToString(activeDocument.Name) ?? string.Empty;
                string fullName = Convert.ToString(activeDocument.FullName) ?? string.Empty;

                if (string.IsNullOrWhiteSpace(fullName) || !Path.IsPathFullyQualified(fullName))
                    return null;

                if (!string.IsNullOrWhiteSpace(documentName) &&
                    !windowTitle.Contains(documentName, StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                return Path.GetFullPath(fullName);
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn(
                    $"Adobe document path取得失敗 process={processName} title=\"{windowTitle}\": {ex.Message}",
                    "状況記録", "5", processName);
                return null;
            }
            finally
            {
                if (document is not null && Marshal.IsComObject(document))
                    Marshal.FinalReleaseComObject(document);

                if (application is not null && Marshal.IsComObject(application))
                    Marshal.FinalReleaseComObject(application);
            }
        }
    }
}
