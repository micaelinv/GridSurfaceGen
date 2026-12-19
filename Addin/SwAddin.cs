using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using GridSurfaceGen.UI;
using Microsoft.Win32;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidWorks.Interop.swpublished;

namespace GridSurfaceGen.Addin
{
    [Guid(AddinGuid)]
    [ComVisible(true)]
    [ProgId("GridSurfaceGen.SwAddin")]
    [ClassInterface(ClassInterfaceType.AutoDispatch)]
    public class SwAddin : ISwAddin
    {
        public const string AddinGuid = "9f186aa6-c079-4c33-99b3-fa8de2758235";
        private const string AddinTitle = "GridSurfaceGen";
        private const string AddinDescription = "Parametric Hexagrid / Isogrid / Orthogrid surface pattern generator";

        private const int MainCmdGroupId = 1;
        private const int GridCmdId = 1;
        private const string ToolsMenuItem = "Grid Surface@Tools";

        private ISldWorks _swApp;
        private ICommandManager _cmdMgr;
        private int _addinCookie;
        private ICommandGroup _cmdGroup;
        private GridPMPage _page;

        #region ISwAddin

        public bool ConnectToSW(object ThisSW, int Cookie)
        {
            try
            {
                _swApp = (ISldWorks)ThisSW;
                _addinCookie = Cookie;

                // Allow SolidWorks to call back into this object via IDispatch.
                _swApp.SetAddinCallbackInfo2(0L, this, _addinCookie);

                _cmdMgr = _swApp.GetCommandManager(_addinCookie);
                AddCommandManagerUI();
                AddToolsMenuItem();
                return true;
            }
            catch (Exception ex)
            {
                try
                {
                    string logPath = System.Environment.ExpandEnvironmentVariables(@"%USERPROFILE%\Desktop\GridSurfaceGen_error.log");
                    File.WriteAllText(logPath, ex.ToString());
                }
                catch
                {
                    // Ignore logging failure so the MessageBox still displays.
                }

                MessageBox.Show(ex.ToString(), "GridSurfaceGen Load Error");
                return false;
            }
        }

        public bool DisconnectFromSW()
        {
            RemoveToolsMenuItem();
            RemoveCommandManagerUI();
            _page = null;
            _cmdMgr = null;
            _swApp = null;
            GC.Collect();
            GC.WaitForPendingFinalizers();
            return true;
        }

        #endregion

        #region CommandManager

        internal static string ResolveIconsDirectory()
        {
            try
            {
                string asmDir = Path.GetDirectoryName(typeof(SwAddin).Assembly.Location);
                if (!string.IsNullOrEmpty(asmDir))
                {
                    string beside = Path.Combine(asmDir, "Resources", "Icons");
                    if (Directory.Exists(beside)) return beside;

                    string projFallback = Path.GetFullPath(Path.Combine(asmDir, @"..\..\..\Resources\Icons"));
                    if (Directory.Exists(projFallback)) return projFallback;
                }
            }
            catch { }
            return null;
        }

        private static string[] ResolveCommandIconPaths()
        {
            string dir = ResolveIconsDirectory();
            if (dir == null) return null;

            string[] names =
            {
                "GridSurface_20.png",
                "GridSurface_32.png",
                "GridSurface_40.png",
                "GridSurface_64.png",
                "GridSurface_96.png",
                "GridSurface_128.png"
            };
            var paths = new string[names.Length];
            for (int i = 0; i < names.Length; i++)
            {
                string full = Path.Combine(dir, names[i]);
                if (!File.Exists(full)) return null;
                paths[i] = full;
            }
            return paths;
        }

        private void AddCommandManagerUI()
        {
            int errors = 0;
            _cmdGroup = _cmdMgr.CreateCommandGroup2(MainCmdGroupId, AddinTitle,
                "Grid surface pattern generator", "Grid surface pattern generator", -1, true, ref errors);

            string[] iconPaths = ResolveCommandIconPaths();
            if (iconPaths != null)
            {
                _cmdGroup.MainIconList = iconPaths;
                _cmdGroup.IconList = iconPaths;
            }

            int itemIdx = _cmdGroup.AddCommandItem2("Grid Surface", -1,
                "Open the Grid Surface PropertyManager page", "Grid Surface",
                0, "ShowGridPage", "GridPageEnable", GridCmdId,
                (int)(swCommandItemType_e.swMenuItem | swCommandItemType_e.swToolbarItem));

            _cmdGroup.HasToolbar = true;
            _cmdGroup.HasMenu = true;
            _cmdGroup.Activate();

            // CommandManager tab (Part documents)
            const int docType = (int)swDocumentTypes_e.swDocPART;
            ICommandTab tab = _cmdMgr.GetCommandTab(docType, AddinTitle);
            if (tab != null)
                _cmdMgr.RemoveCommandTab((CommandTab)tab);

            tab = _cmdMgr.AddCommandTab(docType, AddinTitle);
            ICommandTabBox box = tab.AddCommandTabBox();
            box.AddCommands(
                new int[] { _cmdGroup.CommandID[itemIdx] },
                new int[] { (int)swCommandTabButtonTextDisplay_e.swCommandTabButton_TextBelow });
        }

        private void RemoveCommandManagerUI()
        {
            if (_cmdMgr == null) return;

            ICommandTab tab = _cmdMgr.GetCommandTab((int)swDocumentTypes_e.swDocPART, AddinTitle);
            if (tab != null)
                _cmdMgr.RemoveCommandTab((CommandTab)tab);

            _cmdMgr.RemoveCommandGroup2(MainCmdGroupId, true);
            _cmdGroup = null;
        }

        private void AddToolsMenuItem()
        {
            string iconDir = ResolveIconsDirectory();
            string menuIcon = iconDir != null ? Path.Combine(iconDir, "GridSurface_20.png") : null;
            if (menuIcon != null && !File.Exists(menuIcon)) menuIcon = null;

            // Fallback Tools -> Grid Surface menu item for Part documents
            _swApp.AddMenuItem5(
                (int)swDocumentTypes_e.swDocPART,
                _addinCookie,
                ToolsMenuItem,
                -1,
                "ShowGridPage",
                "GridPageEnable",
                "Open the Grid Surface PropertyManager page",
                menuIcon);
        }

        private void RemoveToolsMenuItem()
        {
            if (_swApp == null) return;
            _swApp.RemoveMenu((int)swDocumentTypes_e.swDocPART, ToolsMenuItem, "ShowGridPage");
        }

        // Callbacks invoked by name from the CommandManager (must be public).
        public void ShowGridPage()
        {
            try
            {
                if (_page != null)
                    _page.Cleanup();

                _page = new GridPMPage(_swApp);
                _page.Show();
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[GridSurfaceGen] ShowGridPage failed: " + ex);
            }
        }

        public int GridPageEnable()
        {
            // Enabled only when a part is active.
            var doc = _swApp != null ? _swApp.ActiveDoc as IModelDoc2 : null;
            return (doc != null && doc.GetType() == (int)swDocumentTypes_e.swDocPART) ? 1 : 0;
        }

        #endregion

        #region COM registration

        [ComRegisterFunction]
        public static void RegisterFunction(Type t)
        {
            string key = "SOFTWARE\\SolidWorks\\Addins\\{" + t.GUID.ToString() + "}";
            string addInIconPath = null;
            try
            {
                string asmDir = Path.GetDirectoryName(t.Assembly.Location);
                if (!string.IsNullOrEmpty(asmDir))
                    addInIconPath = Path.Combine(asmDir, "Resources", "Icons", "GridSurfaceGen_AddIn.bmp");
                if (string.IsNullOrEmpty(addInIconPath) || !File.Exists(addInIconPath))
                {
                    string iconDir = ResolveIconsDirectory();
                    if (!string.IsNullOrEmpty(iconDir))
                        addInIconPath = Path.Combine(iconDir, "GridSurfaceGen_AddIn.bmp");
                }
            }
            catch { }

            using (RegistryKey k = Registry.LocalMachine.CreateSubKey(key))
            {
                k.SetValue(null, 0, RegistryValueKind.DWord);           // 0 = don't load at startup by default
                k.SetValue("Description", AddinDescription);
                k.SetValue("Title", AddinTitle);
                if (!string.IsNullOrEmpty(addInIconPath))
                    k.SetValue("Icon Path", addInIconPath, RegistryValueKind.String);
            }

            // Per-user "load at startup" flag
            string startKey = "Software\\SolidWorks\\AddInsStartup\\{" + t.GUID.ToString() + "}";
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(startKey))
            {
                k.SetValue(null, 1, RegistryValueKind.DWord);
            }
        }

        [ComUnregisterFunction]
        public static void UnregisterFunction(Type t)
        {
            string key = "SOFTWARE\\SolidWorks\\Addins\\{" + t.GUID.ToString() + "}";
            using (RegistryKey k = Registry.LocalMachine.OpenSubKey(key, true))
            {
                if (k != null)
                    k.DeleteValue("Icon Path", false);
            }
            Registry.LocalMachine.DeleteSubKey(key, false);
            Registry.CurrentUser.DeleteSubKey("Software\\SolidWorks\\AddInsStartup\\{" + t.GUID.ToString() + "}", false);
        }

        #endregion
    }
}


