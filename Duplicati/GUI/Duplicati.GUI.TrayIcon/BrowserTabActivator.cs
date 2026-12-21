// Copyright (C) 2026, The Duplicati Team
// https://duplicati.com, hello@duplicati.com
// 
// Permission is hereby granted, free of charge, to any person obtaining a 
// copy of this software and associated documentation files (the "Software"), 
// to deal in the Software without restriction, including without limitation 
// the rights to use, copy, modify, merge, publish, distribute, sublicense, 
// and/or sell copies of the Software, and to permit persons to whom the 
// Software is furnished to do so, subject to the following conditions:
// 
// The above copyright notice and this permission notice shall be included in 
// all copies or substantial portions of the Software.
// 
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS 
// OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, 
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE 
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER 
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING 
// FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER 
// DEALINGS IN THE SOFTWARE.

#nullable enable

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Duplicati.GUI.TrayIcon
{
    /// <summary>
    /// Shows the browser tab that already holds the user interface, so the tray icon does not open another one (#2653).
    /// A web page cannot bring its own tab to the front, but the tabs of the browsers are in the UI automation
    /// tree of Windows, where a tab can be selected. The user interface ends the page title with
    /// <see cref="TitleMark"/> in the tab that is in use, which tells it apart from other pages about Duplicati.
    /// </summary>
    internal static class BrowserTabActivator
    {
        /// <summary>
        /// The log tag used for log messages
        /// </summary>
        private static readonly string LOGTAG = Library.Logging.Log.LogTagFromType(typeof(BrowserTabActivator));

        /// <summary>
        /// The invisible character at the end of the page title of the user interface, in the tab that is in use
        /// </summary>
        public const char TitleMark = '\u2063';

        /// <summary>
        /// The window classes of the browsers whose tabs are looked at: Chromium based browsers (Chrome, Edge,
        /// Brave, Opera, Vivaldi) and Firefox
        /// </summary>
        private static readonly HashSet<string> BrowserWindowClasses = ["Chrome_WidgetWin_1", "MozillaWindowClass"];

        /// <summary>
        /// Tells whether the name of a tab is that of the user interface
        /// </summary>
        /// <param name="tabName">The name of the tab, which some browsers extend after the title</param>
        /// <returns>True if the tab holds the user interface</returns>
        public static bool IsUserInterfaceTab(string? tabName)
            => tabName != null && tabName.Contains(TitleMark);

        /// <summary>
        /// Selects the tab that holds the user interface and brings its window to the front
        /// </summary>
        /// <returns>True if a tab was found and selected, false if a new tab must be opened</returns>
        [SupportedOSPlatform("windows")]
        public static bool TryShowTab()
        {
            try
            {
                var automation = (IUIAutomation)new CUIAutomation();
                var tabItems = automation.CreatePropertyCondition(UIA_ControlTypePropertyId, UIA_TabItemControlTypeId);

                foreach (var window in FindBrowserWindows())
                {
                    var tabs = automation.ElementFromHandle(window).FindAll(TreeScope_Descendants, tabItems);
                    for (var i = 0; i < tabs.Length; i++)
                    {
                        var tab = tabs.GetElement(i);
                        if (!IsUserInterfaceTab(tab.GetCurrentPropertyValue(UIA_NamePropertyId) as string))
                            continue;
                        if (tab.GetCurrentPattern(UIA_SelectionItemPatternId) is not IUIAutomationSelectionItemPattern selection)
                            continue;

                        selection.Select();
                        if (IsIconic(window))
                            ShowWindow(window, SW_RESTORE);
                        SetForegroundWindow(window);
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                // A browser that is closing, or one that does not answer, makes the tray open a new tab as before
                Duplicati.Library.Logging.Log.WriteVerboseMessage(LOGTAG, "ActiveTabSearchFailed", ex, "Failed to locate the active tab");
            }

            return false;
        }

        /// <summary>
        /// Lists the visible top level windows of the browsers
        /// </summary>
        [SupportedOSPlatform("windows")]
        private static List<IntPtr> FindBrowserWindows()
        {
            var windows = new List<IntPtr>();
            var className = new StringBuilder(256);
            EnumWindows((window, _) =>
            {
                className.Clear();
                if (IsWindowVisible(window) && GetClassName(window, className, className.Capacity) > 0 && BrowserWindowClasses.Contains(className.ToString()))
                    windows.Add(window);
                return true;
            }, IntPtr.Zero);
            return windows;
        }

        private const int UIA_ControlTypePropertyId = 30003;
        private const int UIA_NamePropertyId = 30005;
        private const int UIA_TabItemControlTypeId = 50019;
        private const int UIA_SelectionItemPatternId = 10010;
        private const int TreeScope_Descendants = 4;
        private const int SW_RESTORE = 9;

        private delegate bool EnumWindowsProc(IntPtr window, IntPtr parameter);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr parameter);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr window);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr window, StringBuilder className, int maxCount);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr window);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr window, int command);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr window);

        // The UI automation interfaces of UIAutomationClient.h, with the methods before the ones used kept in their places

        [ComImport, Guid("ff48dba4-60ef-4201-aa87-54103eef594e")]
        private class CUIAutomation { }

        [ComImport, Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomation
        {
            void CompareElements();
            void CompareRuntimeIds();
            void GetRootElement();
            IUIAutomationElement ElementFromHandle(IntPtr window);
            void ElementFromPoint();
            void GetFocusedElement();
            void GetRootElementBuildCache();
            void ElementFromHandleBuildCache();
            void ElementFromPointBuildCache();
            void GetFocusedElementBuildCache();
            void CreateTreeWalker();
            void get_ControlViewWalker();
            void get_ContentViewWalker();
            void get_RawViewWalker();
            void get_RawViewCondition();
            void get_ControlViewCondition();
            void get_ContentViewCondition();
            void CreateCacheRequest();
            void CreateTrueCondition();
            void CreateFalseCondition();
            IUIAutomationCondition CreatePropertyCondition(int propertyId, [MarshalAs(UnmanagedType.Struct)] object value);
        }

        [ComImport, Guid("352ffba8-0973-437c-a61f-f64cafd81df9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationCondition { }

        [ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationElement
        {
            void SetFocus();
            void GetRuntimeId();
            void FindFirst();
            IUIAutomationElementArray FindAll(int scope, IUIAutomationCondition condition);
            void FindFirstBuildCache();
            void FindAllBuildCache();
            void BuildUpdatedCache();
            [return: MarshalAs(UnmanagedType.Struct)]
            object GetCurrentPropertyValue(int propertyId);
            void GetCurrentPropertyValueEx();
            void GetCachedPropertyValue();
            void GetCachedPropertyValueEx();
            void GetCurrentPatternAs();
            void GetCachedPatternAs();
            [return: MarshalAs(UnmanagedType.IUnknown)]
            object GetCurrentPattern(int patternId);
        }

        [ComImport, Guid("14314595-b4bc-4055-95f2-58f2e42c9855"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationElementArray
        {
            int Length { get; }
            IUIAutomationElement GetElement(int index);
        }

        [ComImport, Guid("a8efa66a-0fda-421a-9194-38021f3578ea"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationSelectionItemPattern
        {
            void Select();
        }
    }
}
