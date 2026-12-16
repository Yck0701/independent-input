using System;
using System.Reflection;

namespace IndependentInput
{
    internal static class PluginPreview
    {
        private static CursorDemo window;

        // Only called on the MCP server's UI thread.
        public static object Show()
        {
            if (window != null && !window.IsDisposed)
                return new { visible = window.Visible, hwnd = window.Handle.ToInt64(), alreadyOpen = true };

            var demo = new CursorDemo(Assembly.GetExecutingAssembly().Location, "--preview-router");
            demo.FormClosed += delegate { window = null; };
            window = demo;
            try { demo.Show(); }
            catch { window = null; demo.Dispose(); throw; }
            return new { visible = demo.Visible, hwnd = demo.Handle.ToInt64(), alreadyOpen = false };
        }

        public static void Close()
        {
            if (window != null) window.Close();
        }
    }
}
