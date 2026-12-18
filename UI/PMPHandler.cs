using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Windows.Forms;
using GridSurfaceGen.Builder;
using GridSurfaceGen.Models;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidWorks.Interop.swpublished;

namespace GridSurfaceGen.UI
{
    /// <summary>
    /// PropertyManager page event handler with live temporary-wireframe preview.
    /// Caches all UI values in a plain C# <see cref="GridParameters"/> instance updated solely
    /// from SolidWorks callback arguments; never reads COM control properties after creation.
    /// </summary>
    public class PMPHandler : IPropertyManagerPage2Handler9
    {
        private static readonly string PreviewLogPath =
            System.Environment.ExpandEnvironmentVariables(@"%USERPROFILE%\Desktop\GridSurfaceGen_preview.log");

        private readonly GridPMPage _page;
        private readonly GridParameters _currentParams;
        private readonly List<IBody2> _previewBodies = new List<IBody2>();
        private IModelDoc2 _activeModelDoc;
        private GridParameters _pending;   // cloned on OK, built in AfterClose
        private bool _isPageOpen;
        private bool _isClosing;
        private bool _isUpdatingPreview;

        public PMPHandler(GridPMPage page)
        {
            _page = page;
            _currentParams = page.CreateDefaultParameters();
            _isPageOpen = false;
            _isClosing = false;
            _isUpdatingPreview = false;
        }

        private static void LogPreview(string msg)
        {
            string line = string.Format("{0:HH:mm:ss.fff} {1}", DateTime.Now, msg);
            Debug.WriteLine("[GridSurfaceGen.Preview] " + line);
            try
            {
                File.AppendAllText(PreviewLogPath, line + System.Environment.NewLine);
            }
            catch
            {
                // Never disrupt UI callbacks if logging fails.
            }
        }

        private IModelDoc2 GetActiveDoc()
        {
            if (_activeModelDoc != null) return _activeModelDoc;
            _activeModelDoc = _page.SwApp != null ? _page.SwApp.ActiveDoc as IModelDoc2 : null;
            return _activeModelDoc;
        }

        internal void ClearPreview(bool redraw)
        {
            IModelDoc2 doc = GetActiveDoc();
            GridSolidWorksBuilder.ClearLivePreview(doc, _previewBodies, redraw);
        }

        private static GridParameters CloneParameters(GridParameters src)
        {
            return new GridParameters
            {
                PatternType = src.PatternType,
                Direction = src.Direction,
                PreviewMode = src.PreviewMode,
                EvenSpacingAround = src.EvenSpacingAround,
                StaggerOddRows = src.StaggerOddRows,
                PolygonSideMm = src.PolygonSideMm,
                PatternAngleDeg = src.PatternAngleDeg,
                CircumferentialCount = src.CircumferentialCount,
                AxialRows = src.AxialRows,
                RibThicknessMm = src.RibThicknessMm,
                PocketDepthMm = src.PocketDepthMm,
                TopMarginMm = src.TopMarginMm,
                BottomMarginMm = src.BottomMarginMm,
                PreviewSketchOnly = src.PreviewSketchOnly,
                SelectedFaceCount = src.SelectedFaceCount,
                SelectedFace = src.SelectedFace,
                SelectedFaces = src.SelectedFaces != null ? new List<object>(src.SelectedFaces) : new List<object>()
            };
        }

        private void ApplyNumberValue(int id, double value)
        {
            switch (id)
            {
                case GridPMPage.PolygonSideId:
                    _currentParams.PolygonSideMm = value * 1000.0;
                    break;
                case GridPMPage.RibThkId:
                    _currentParams.RibThicknessMm = value * 1000.0;
                    break;
                case GridPMPage.DepthId:
                    _currentParams.PocketDepthMm = value * 1000.0;
                    break;
                case GridPMPage.PatternAngleId:
                    _currentParams.PatternAngleDeg = value * (180.0 / Math.PI);
                    break;
                case GridPMPage.TopMarginId:
                    _currentParams.TopMarginMm = value * 1000.0;
                    break;
                case GridPMPage.BotMarginId:
                    _currentParams.BottomMarginMm = value * 1000.0;
                    break;
            }
        }

        private string FormatParamsSummary()
        {
            return string.Format("pattern={0} dir={1} mode={2} side={3:F2}mm rib={4:F2}mm depth={5:F2}mm angle={6:F1}deg top={7:F1}mm bot={8:F1}mm stagger={9} faces={10}",
                _currentParams.PatternType,
                _currentParams.Direction,
                _currentParams.PreviewMode,
                _currentParams.PolygonSideMm,
                _currentParams.RibThicknessMm,
                _currentParams.PocketDepthMm,
                _currentParams.PatternAngleDeg,
                _currentParams.TopMarginMm,
                _currentParams.BottomMarginMm,
                _currentParams.StaggerOddRows,
                _currentParams.SelectedFaceCount);
        }

        private void UpdatePreview(string source)
        {
            if (!_isPageOpen || _isClosing)
            {
                LogPreview(string.Format("UpdatePreview({0}) skipped: isPageOpen={1}, isClosing={2}", source, _isPageOpen, _isClosing));
                return;
            }

            if (_isUpdatingPreview)
            {
                LogPreview(string.Format("UpdatePreview({0}) skipped: already updating", source));
                return;
            }

            _isUpdatingPreview = true;
            try
            {
                var totalSw = Stopwatch.StartNew();
                var sw = new Stopwatch();
                long clearMs = 0, buildMs = 0, redrawMs = 0;

                IModelDoc2 doc = GetActiveDoc();
                string statusText = null;
                int prevCount = _previewBodies.Count;

                // Always hide and release previous temporary wire bodies before creating new ones.
                sw.Restart();
                ClearPreview(false);
                sw.Stop();
                clearMs = sw.ElapsedMilliseconds;

                if (_currentParams.SelectedFaceCount == 0)
                {
                    statusText = "Preview: select conical/cylindrical face";
                    LogPreview(string.Format("UpdatePreview({0}) -> no face selected (cleared {1} bodies in {2} ms)",
                        source, prevCount, clearMs));
                }
                else
                {
                    sw.Restart();
                    int stepDeg = (_currentParams.PreviewMode == PreviewMode.SketchOnly) ? 8 : 15;
                    var builder = new GridSolidWorksBuilder(_page.SwApp);
                    int cells = builder.BuildLivePreview(_currentParams, stepDeg, _previewBodies, false);
                    sw.Stop();
                    buildMs = sw.ElapsedMilliseconds;

                    if (doc != null)
                    {
                        sw.Restart();
                        doc.GraphicsRedraw2();
                        var view = doc.ActiveView as IModelView;
                        if (view != null)
                            view.GraphicsRedraw(null);
                        sw.Stop();
                        redrawMs = sw.ElapsedMilliseconds;
                    }

                    totalSw.Stop();
                    statusText = string.Format("Preview: {0} cells (sample shown, {1} ms)", cells, totalSw.ElapsedMilliseconds);
                    LogPreview(string.Format(
                        "UpdatePreview({0}) -> RAN: {1} cells (sample), total={2} ms (clear={3} ms/{4} bodies, build={5} ms/{6} bodies, redraw={7} ms) [{8}]",
                        source, cells, totalSw.ElapsedMilliseconds, clearMs, prevCount, buildMs, _previewBodies.Count, redrawMs, FormatParamsSummary()));
                }

                if (statusText != null && _isPageOpen && !_isClosing)
                    _page.SetPreviewStatus(statusText);

                if (_currentParams.SelectedFaceCount == 0 && prevCount > 0 && doc != null)
                {
                    doc.GraphicsRedraw2();
                    var view = doc.ActiveView as IModelView;
                    if (view != null)
                        view.GraphicsRedraw(null);
                }
            }
            catch (Exception ex)
            {
                LogPreview(string.Format("UpdatePreview({0}) ERROR: {1}", source, ex));
                try { ClearPreview(true); }
                catch { }
                if (_isPageOpen && !_isClosing)
                    _page.SetPreviewStatus("Preview error: " + ex.Message);
            }
            finally
            {
                _isUpdatingPreview = false;
            }
        }

        public void AfterActivation()
        {
            if (_isClosing)
            {
                LogPreview("AfterActivation skipped: page is closing");
                return;
            }

            _isPageOpen = true;
            _activeModelDoc = _page.SwApp != null ? _page.SwApp.ActiveDoc as IModelDoc2 : null;
            _page.SetActive(true);
            _page.ReadSelectedFacesInto(_currentParams);

            LogPreview("========== AfterActivation ==========");
            LogPreview("Initial params: " + FormatParamsSummary());
            _page.SetPreviewStatus("Preview: off (click Refresh preview now)");
        }

        public void OnClose(int Reason)
        {
            LogPreview("OnClose reason=" + Reason);
            _isPageOpen = false;
            _isClosing = true;
            _page.SetActive(false);
            ClearPreview(true);

            if (Reason == (int)swPropertyManagerPageCloseReasons_e.swPropertyManagerPageClose_Okay)
            {
                GridParameters p = CloneParameters(_currentParams);
                _page.SetLastParameters(p);
                Debug.WriteLine("[GridSurfaceGen] OK clicked. GridParameters:");
                Debug.WriteLine("  PatternType          = " + p.PatternType);
                Debug.WriteLine("  Direction            = " + p.Direction);
                Debug.WriteLine("  PreviewMode          = " + p.PreviewMode);
                Debug.WriteLine("  EvenSpacingAround    = " + p.EvenSpacingAround);
                Debug.WriteLine("  StaggerOddRows       = " + p.StaggerOddRows);
                Debug.WriteLine("  PolygonSideMm        = " + p.PolygonSideMm);
                Debug.WriteLine("  PatternAngleDeg      = " + p.PatternAngleDeg);
                Debug.WriteLine("  CircumferentialCount = " + p.CircumferentialCount);
                Debug.WriteLine("  AxialRows            = " + p.AxialRows);
                Debug.WriteLine("  RibThicknessMm       = " + p.RibThicknessMm);
                Debug.WriteLine("  PocketDepthMm        = " + p.PocketDepthMm);
                Debug.WriteLine("  TopMarginMm          = " + p.TopMarginMm);
                Debug.WriteLine("  BottomMarginMm       = " + p.BottomMarginMm);
                Debug.WriteLine("  SelectedFaceCount    = " + p.SelectedFaceCount);
                _pending = p;
            }
            else
            {
                Debug.WriteLine("[GridSurfaceGen] Page closed, reason=" + Reason);
            }
        }

        public void AfterClose()
        {
            LogPreview("AfterClose");
            _isPageOpen = false;
            _isClosing = true;
            _page.SetActive(false);

            try
            {
                ClearPreview(true);

                GridParameters p = _pending;
                _pending = null;
                if (p == null) return;

                ISldWorks app = _page.SwApp;
                var builder = new GridSolidWorksBuilder(app);
                BuildResult r = builder.Build(p);
                Debug.WriteLine("[GridSurfaceGen] Build result: success=" + r.Success + " mode=" + r.Mode +
                                " fallback=" + r.UsedFallback + " cells=" + r.CellCount + " :: " + r.Message);

                if (!r.Success)
                    MessageBox.Show(r.Message, "GridSurfaceGen Build Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                else if (r.UsedFallback)
                    app.SendMsgToUser2("GridSurfaceGen: " + r.Message,
                        (int)swMessageBoxIcon_e.swMbWarning, (int)swMessageBoxBtn_e.swMbOk);
            }
            finally
            {
                _activeModelDoc = null;
                // Release stale COM control/page references only after AfterClose has completely finished.
                _page.MarkClosed();
            }
        }

        public void OnSelectionboxListChanged(int Id, int Count)
        {
            LogPreview(string.Format("OnSelectionboxListChanged id={0} count={1} isPageOpen={2}", Id, Count, _isPageOpen));
            if (!_isPageOpen) return;
            if (Id == GridPMPage.SelFaceId)
                _page.ReadSelectedFacesInto(_currentParams);
        }

        public void OnComboboxSelectionChanged(int Id, int Item)
        {
            LogPreview(string.Format("OnComboboxSelectionChanged id={0} item={1} (cached only)", Id, Item));
            switch (Id)
            {
                case GridPMPage.PreviewModeId:
                    _currentParams.PreviewMode = (PreviewMode)Item;
                    break;
                case GridPMPage.DirectionId:
                    _currentParams.Direction = (GridDirection)Item;
                    _currentParams.PreviewSketchOnly = (_currentParams.Direction == GridDirection.SketchOnly);
                    break;
                case GridPMPage.PatternId:
                    _currentParams.PatternType = (PatternType)Item;
                    break;
            }
        }

        public void OnCheckboxCheck(int Id, bool Checked)
        {
            LogPreview(string.Format("OnCheckboxCheck id={0} checked={1} (cached only)", Id, Checked));
            switch (Id)
            {
                case GridPMPage.EvenSpacingId:
                    _currentParams.EvenSpacingAround = Checked;
                    break;
                case GridPMPage.StaggerRowsId:
                    _currentParams.StaggerOddRows = Checked;
                    break;
            }
        }

        public void OnButtonPress(int Id)
        {
            LogPreview(string.Format("OnButtonPress id={0} isPageOpen={1}", Id, _isPageOpen));
            if (Id == GridPMPage.RefreshBtnId)
            {
                if (_isPageOpen) _page.ReadSelectedFacesInto(_currentParams);
                UpdatePreview("OnButtonPress");
            }
        }

        public void OnNumberboxChanged(int Id, double Value)
        {
            LogPreview(string.Format("OnNumberboxChanged id={0} value={1:G} (cached only)", Id, Value));
            ApplyNumberValue(Id, Value);
        }

        public void OnNumberBoxTrackingCompleted(int Id, double Value)
        {
            LogPreview(string.Format("OnNumberBoxTrackingCompleted id={0} value={1:G} (cached only)", Id, Value));
            ApplyNumberValue(Id, Value);
        }

        public bool OnHelp() { return true; }
        public bool OnPreviousPage() { return true; }
        public bool OnNextPage() { return true; }
        public bool OnPreview() { return true; }
        public void OnWhatsNew() { }
        public void OnUndo() { }
        public void OnRedo() { }
        public bool OnTabClicked(int Id) { return true; }
        public void OnGroupExpand(int Id, bool Expanded) { }
        public void OnGroupCheck(int Id, bool Checked) { }
        public void OnOptionCheck(int Id) { }
        public void OnTextboxChanged(int Id, string Text) { }
        public void OnComboboxEditChanged(int Id, string Text) { }
        public void OnListboxSelectionChanged(int Id, int Item) { }
        public void OnSelectionboxFocusChanged(int Id) { }
        public void OnSelectionboxCalloutCreated(int Id) { }
        public void OnSelectionboxCalloutDestroyed(int Id) { }
        public bool OnSubmitSelection(int Id, object Selection, int SelType, ref string ItemText) { return true; }
        public int OnActiveXControlCreated(int Id, bool Status) { return 0; }
        public void OnSliderPositionChanged(int Id, double Value) { }
        public void OnSliderTrackingCompleted(int Id, double Value) { }
        public bool OnKeystroke(int Wparam, int Message, int Lparam, int Id) { return true; }
        public void OnPopupMenuItem(int Id) { }
        public void OnPopupMenuItemUpdate(int Id, ref int retval) { }
        public void OnGainedFocus(int Id) { }
        public void OnLostFocus(int Id) { }
        public int OnWindowFromHandleControlCreated(int Id, bool Status) { return 0; }
        public void OnListboxRMBUp(int Id, int PosX, int PosY) { }
    }
}
