using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Windows.Forms;
using GridSurfaceGen.Builder;
using GridSurfaceGen.Features;
using GridSurfaceGen.Models;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidWorks.Interop.swpublished;

namespace GridSurfaceGen.UI
{
    /// <summary>
    /// PropertyManager page event handler with instant immediate-mode OpenGL preview and MacroFeature commit.
    /// Caches all UI values in a plain C# <see cref="GridParameters"/> instance updated solely
    /// from SolidWorks callback arguments; never reads COM control properties after creation.
    /// </summary>
    public class PMPHandler : IPropertyManagerPage2Handler9
    {
        private static readonly string PreviewLogPath =
            System.Environment.ExpandEnvironmentVariables(@"%USERPROFILE%\Desktop\GridSurfaceGen_preview.log");

        private readonly GridPMPage _page;
        private readonly GridParameters _currentParams;
        private readonly OpenGlPreviewRenderer _glPreview = new OpenGlPreviewRenderer();
        private readonly IFeature _editFeature;
        private readonly IMacroFeatureData _editData;
        private IModelDoc2 _activeModelDoc;
        private GridParameters _pending;   // cloned on OK, committed in AfterClose
        private bool _isPageOpen;
        private bool _isClosing;
        private bool _isUpdatingPreview;
        private bool _pendingRefresh;
        private bool _pendingAllowWhenOff;
        private string _lastPreviewKey;

        public PMPHandler(GridPMPage page)
            : this(page, null, null, null, null)
        {
        }

        public PMPHandler(GridPMPage page, GridParameters initialParams,
                          IModelDoc2 editDoc, IFeature editFeature, IMacroFeatureData editData)
        {
            _page = page;
            _currentParams = initialParams != null ? CloneParameters(initialParams) : page.CreateDefaultParameters();
            _activeModelDoc = editDoc;
            _editFeature = editFeature;
            _editData = editData;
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
            _glPreview.Detach();
            if (redraw)
            {
                IModelDoc2 doc = GetActiveDoc();
                if (doc != null)
                {
                    try { doc.GraphicsRedraw2(); }
                    catch { }
                }
            }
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
                OrthoSquare = src.OrthoSquare,
                OrthoHeightMm = src.OrthoHeightMm,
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
                case GridPMPage.OrthoHeightId:
                    _currentParams.OrthoHeightMm = value * 1000.0;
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
            return string.Format("pattern={0} dir={1} mode={2} side={3:F2}mm orthoSq={4} orthoH={5:F2}mm rib={6:F2}mm depth={7:F2}mm angle={8:F1}deg top={9:F1}mm bot={10:F1}mm stagger={11} faces={12}",
                _currentParams.PatternType,
                _currentParams.Direction,
                _currentParams.PreviewMode,
                _currentParams.PolygonSideMm,
                _currentParams.OrthoSquare,
                _currentParams.OrthoHeightMm,
                _currentParams.RibThicknessMm,
                _currentParams.PocketDepthMm,
                _currentParams.PatternAngleDeg,
                _currentParams.TopMarginMm,
                _currentParams.BottomMarginMm,
                _currentParams.StaggerOddRows,
                _currentParams.SelectedFaceCount);
        }

        private void UpdatePreview(string source, bool allowWhenOff)
        {
            if (!_isPageOpen || _isClosing)
            {
                LogPreview(string.Format("UpdatePreview({0}) RETURN EARLY: isPageOpen={1}, isClosing={2}", source, _isPageOpen, _isClosing));
                return;
            }

            if (_isUpdatingPreview)
            {
                _pendingRefresh = true;
                if (allowWhenOff) _pendingAllowWhenOff = true;
                LogPreview(string.Format("UpdatePreview({0}) COALESCED: already updating (pendingRefresh=true)", source));
                return;
            }

            _isUpdatingPreview = true;
            try
            {
                bool curAllowWhenOff = allowWhenOff;
                do
                {
                    _pendingRefresh = false;
                    _pendingAllowWhenOff = false;

                    IModelDoc2 doc = GetActiveDoc();
                    string statusText;

                    if (!curAllowWhenOff && _currentParams.PreviewMode == PreviewMode.Off)
                    {
                        _glPreview.Clear();
                        statusText = "Preview: off";
                        LogPreview(string.Format("UpdatePreview({0}) -> OFF (glAttached={1}, gen={2}, draws={3})",
                            source, _glPreview.IsAttached, _glPreview.Generation, _glPreview.DrawCount));
                    }
                    else if (_currentParams.SelectedFaceCount == 0)
                    {
                        _glPreview.Clear();
                        statusText = "Preview: select conical/cylindrical face";
                        LogPreview(string.Format("UpdatePreview({0}) -> NO FACE (glAttached={1}, gen={2}, draws={3})",
                            source, _glPreview.IsAttached, _glPreview.Generation, _glPreview.DrawCount));
                    }
                    else
                    {
                        _glPreview.Attach(doc);
                        var sw = Stopwatch.StartNew();
                        int stepDeg = (_currentParams.PreviewMode == PreviewMode.SketchOnly) ? 8 : 18;
                        var builder = new GridSolidWorksBuilder(_page.SwApp);
                        double[] cellVerts, ringVerts;
                        int cells = builder.BuildPreviewVertices(_currentParams, stepDeg, out cellVerts, out ringVerts);
                        _glPreview.SetGeometry(cellVerts, ringVerts, _currentParams.Direction == GridDirection.AddRib);
                        _lastPreviewKey = FormatParamsSummary();
                        sw.Stop();

                        statusText = string.Format("Preview: {0} cells ({1} ms GL)", cells, sw.ElapsedMilliseconds);
                        LogPreview(string.Format(
                            "UpdatePreview({0}) -> RAN: {1} cells, {2} verts in {3} ms (glAttached={4}, gen={5}, drawsBefore={6}) [{7}]",
                            source, cells, cellVerts != null ? cellVerts.Length / 3 : 0, sw.ElapsedMilliseconds,
                            _glPreview.IsAttached, _glPreview.Generation, _glPreview.DrawCount, FormatParamsSummary()));
                    }

                    if (_isPageOpen && !_isClosing)
                        _page.SetPreviewStatus(statusText);

                    if (doc != null)
                        doc.GraphicsRedraw2();

                    curAllowWhenOff = _pendingAllowWhenOff;
                }
                while (_pendingRefresh && _isPageOpen && !_isClosing);
            }
            catch (Exception ex)
            {
                _glPreview.Clear();
                LogPreview(string.Format("UpdatePreview({0}) ERROR: {1}", source, ex));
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
            // Reset all state flags cleanly on activation so no prior error/close can leave them stuck.
            _isClosing = false;
            _isUpdatingPreview = false;
            _pendingRefresh = false;
            _pendingAllowWhenOff = false;
            _lastPreviewKey = null;
            _isPageOpen = true;

            if (_activeModelDoc == null)
                _activeModelDoc = _page.SwApp != null ? _page.SwApp.ActiveDoc as IModelDoc2 : null;
            _page.SetActive(true);
            _page.UpdateOrthoControlsVisibility(_currentParams.PatternType, _currentParams.OrthoSquare);
            _page.ReadSelectedFacesInto(_currentParams);
            _glPreview.Attach(_activeModelDoc);

            string asmPath = "unknown";
            string asmTime = "unknown";
            try
            {
                asmPath = typeof(PMPHandler).Assembly.Location;
                if (!string.IsNullOrEmpty(asmPath) && File.Exists(asmPath))
                    asmTime = File.GetLastWriteTime(asmPath).ToString("yyyy-MM-dd HH:mm:ss");
            }
            catch { }

            LogPreview("========== AfterActivation (edit=" + (_editFeature != null) + ") ==========");
            LogPreview("Loaded DLL: " + asmPath + " (modified " + asmTime + ")");
            LogPreview("Initial params: " + FormatParamsSummary());
            UpdatePreview("AfterActivation", false);
        }

        public void OnClose(int Reason)
        {
            LogPreview("OnClose reason=" + Reason);
            _isPageOpen = false;
            _isClosing = true;
            _lastPreviewKey = null;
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
                Debug.WriteLine("  OrthoSquare          = " + p.OrthoSquare);
                Debug.WriteLine("  OrthoHeightMm        = " + p.OrthoHeightMm);
                Debug.WriteLine("  PatternAngleDeg      = " + p.PatternAngleDeg);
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
            _lastPreviewKey = null;
            _page.SetActive(false);

            try
            {
                ClearPreview(true);

                IModelDoc2 doc = GetActiveDoc();
                ISldWorks app = _page.SwApp;
                GridParameters p = _pending;
                _pending = null;

                // Edit existing MacroFeature mode
                if (_editFeature != null && _editData != null)
                {
                    if (p == null)
                    {
                        try { _editData.ReleaseSelectionAccess(); }
                        catch { }
                        return;
                    }

                    try
                    {
                        GridMacroFeature.WriteParametersAndSelections(_editData, p);
                        bool ok = _editFeature.ModifyDefinition(_editData, doc, null);
                        if (!ok)
                        {
                            try { _editData.ReleaseSelectionAccess(); }
                            catch { }
                            MessageBox.Show("Failed to modify GridSurface feature definition. Check Desktop\\GridSurfaceGen_build.log.",
                                "GridSurfaceGen Edit Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        }
                    }
                    catch (Exception ex)
                    {
                        try { _editData.ReleaseSelectionAccess(); }
                        catch { }
                        MessageBox.Show("Error updating GridSurface feature: " + ex.Message,
                            "GridSurfaceGen Edit Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                    return;
                }

                // Create new feature mode
                if (p == null) return;

                if (p.PreviewSketchOnly || p.Direction == GridDirection.SketchOnly)
                {
                    var builder = new GridSolidWorksBuilder(app);
                    BuildResult r = builder.Build(p);
                    if (!r.Success)
                        MessageBox.Show(r.Message, "GridSurfaceGen Sketch Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                else
                {
                    string err;
                    IFeature feat = GridMacroFeature.Insert(app, doc, p, out err);
                    if (feat == null)
                    {
                        MessageBox.Show(err ?? "Failed to insert GridSurface MacroFeature.",
                            "GridSurfaceGen Build Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                }
            }
            finally
            {
                _glPreview.Detach();
                _activeModelDoc = null;
                if (_editFeature != null)
                    GridMacroFeature.ClearActiveEditPage();
                _page.MarkClosed();
            }
        }

        public void OnSelectionboxListChanged(int Id, int Count)
        {
            LogPreview(string.Format("OnSelectionboxListChanged id={0} count={1} [open={2} closing={3} updating={4}]",
                Id, Count, _isPageOpen, _isClosing, _isUpdatingPreview));
            if (!_isPageOpen) return;
            if (Id == GridPMPage.SelFaceId)
            {
                _page.ReadSelectedFacesInto(_currentParams);
                UpdatePreview("OnSelectionboxListChanged", false);
            }
        }

        public void OnComboboxSelectionChanged(int Id, int Item)
        {
            LogPreview(string.Format("OnComboboxSelectionChanged id={0} item={1} [open={2} closing={3} updating={4}]",
                Id, Item, _isPageOpen, _isClosing, _isUpdatingPreview));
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
                    if (_isPageOpen && !_isClosing)
                        _page.UpdateOrthoControlsVisibility(_currentParams.PatternType, _currentParams.OrthoSquare);
                    break;
            }
            UpdatePreview("OnComboboxSelectionChanged", false);
        }

        public void OnCheckboxCheck(int Id, bool Checked)
        {
            LogPreview(string.Format("OnCheckboxCheck id={0} checked={1} [open={2} closing={3} updating={4}]",
                Id, Checked, _isPageOpen, _isClosing, _isUpdatingPreview));
            switch (Id)
            {
                case GridPMPage.EvenSpacingId:
                    _currentParams.EvenSpacingAround = Checked;
                    break;
                case GridPMPage.StaggerRowsId:
                    _currentParams.StaggerOddRows = Checked;
                    break;
                case GridPMPage.OrthoSquareId:
                    _currentParams.OrthoSquare = Checked;
                    if (_isPageOpen && !_isClosing)
                        _page.UpdateOrthoControlsVisibility(_currentParams.PatternType, _currentParams.OrthoSquare);
                    break;
            }
            UpdatePreview("OnCheckboxCheck", false);
        }

        public void OnButtonPress(int Id)
        {
            LogPreview(string.Format("OnButtonPress id={0} [open={1} closing={2} updating={3}]",
                Id, _isPageOpen, _isClosing, _isUpdatingPreview));
            if (Id == GridPMPage.RefreshBtnId)
            {
                if (_isPageOpen) _page.ReadSelectedFacesInto(_currentParams);
                UpdatePreview("OnButtonPress", true);
            }
        }

        public void OnNumberboxChanged(int Id, double Value)
        {
            LogPreview(string.Format("OnNumberboxChanged id={0} value={1:G} [open={2} closing={3} updating={4}]",
                Id, Value, _isPageOpen, _isClosing, _isUpdatingPreview));
            ApplyNumberValue(Id, Value);
            UpdatePreview("OnNumberboxChanged", false);
        }

        public void OnNumberBoxTrackingCompleted(int Id, double Value)
        {
            ApplyNumberValue(Id, Value);
            string key = FormatParamsSummary();
            if (key == _lastPreviewKey)
            {
                LogPreview(string.Format("OnNumberBoxTrackingCompleted id={0} value={1:G} skipped: value already previewed", Id, Value));
                return;
            }
            LogPreview(string.Format("OnNumberBoxTrackingCompleted id={0} value={1:G} [open={2} closing={3} updating={4}]",
                Id, Value, _isPageOpen, _isClosing, _isUpdatingPreview));
            UpdatePreview("OnNumberBoxTrackingCompleted", false);
        }

        public bool OnHelp() { return false; }
        public bool OnPreviousPage() { return false; }
        public bool OnNextPage() { return false; }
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
        // Return false so SolidWorks processes typing, 'mm' autocomplete, Tab, and Enter normally.
        public bool OnKeystroke(int Wparam, int Message, int Lparam, int Id) { return false; }
        public void OnPopupMenuItem(int Id) { }
        public void OnPopupMenuItemUpdate(int Id, ref int retval) { }
        public void OnGainedFocus(int Id) { }
        public void OnLostFocus(int Id)
        {
            LogPreview(string.Format("OnLostFocus id={0} [open={1} closing={2} updating={3}]",
                Id, _isPageOpen, _isClosing, _isUpdatingPreview));
        }
        public int OnWindowFromHandleControlCreated(int Id, bool Status) { return 0; }
        public void OnListboxRMBUp(int Id, int PosX, int PosY) { }
    }
}
