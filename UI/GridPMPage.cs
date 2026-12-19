using System;
using System.Collections.Generic;
using GridSurfaceGen.Models;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace GridSurfaceGen.UI
{
    /// <summary>
    /// Builds and shows the Grid Surface PropertyManager page with collapsible groups and side-by-side labels.
    /// COM control references are NEVER read or mutated after Create(); PMPHandler caches all UI values
    /// directly from SolidWorks callback arguments. Supports both Create and MacroFeature Edit modes.
    /// </summary>
    public class GridPMPage
    {
        // Group IDs
        private const int GroupPreviewId = 1;
        private const int GroupFacesId = 2;
        private const int GroupModeId = 3;
        private const int GroupMappingId = 4;
        private const int GroupLayoutId = 5;

        // Control IDs (associated side-by-side labels use 100 + controlId)
        public const int PreviewStatusId = 10;
        public const int PreviewModeId = 11;
        public const int RefreshBtnId = 12;

        public const int SelFaceId = 20;
        public const int DirectionId = 30;

        public const int MappingId = 40;
        public const int EvenSpacingId = 41;
        public const int StaggerRowsId = 42;

        public const int PatternId = 50;
        public const int PolygonSideId = 51;
        public const int RibThkId = 52;
        public const int DepthId = 53;
        public const int PatternAngleId = 54;
        public const int TopMarginId = 55;
        public const int BotMarginId = 56;
        public const int OrthoSquareId = 57;
        public const int OrthoHeightId = 58;

        public const int FaceSelMark = 1;
        private const int LabelIdOffset = 100;

        // Side-by-side column geometry in SolidWorks dialog units (0..100 horizontal)
        private const short LabelLeft = 0;
        private const short LabelWidth = 46;
        private const short ControlLeft = 48;
        private const short ControlWidth = 52;
        private const short FirstRowTop = 14;
        private const short RowHeight = 16;

        // Strong static references keep the active page and handler alive so .NET GC never disconnects COM wrappers.
        private static IPropertyManagerPage2 _livePageRef;
        private static PMPHandler _liveHandlerRef;

        private readonly ISldWorks _swApp;
        private readonly List<object> _pinnedControls = new List<object>();
        private PMPHandler _handler;
        private IPropertyManagerPage2 _page;
        private bool _isActive;
        private bool _wasClosed;

        private IPropertyManagerPageLabel _previewStatus;
        private IPropertyManagerPageCombobox _previewModeCombo;
        private IPropertyManagerPageButton _refreshBtn;
        private IPropertyManagerPageSelectionbox _selFace;
        private IPropertyManagerPageCombobox _directionCombo;
        private IPropertyManagerPageCombobox _mappingCombo;
        private IPropertyManagerPageCheckbox _evenSpacingCheck;
        private IPropertyManagerPageCheckbox _staggerRowsCheck;
        private IPropertyManagerPageCombobox _patternCombo;
        private IPropertyManagerPageCheckbox _orthoSquareCheck;
        private IPropertyManagerPageLabel _orthoHeightLabel;
        private IPropertyManagerPageNumberbox _polygonSide, _orthoHeight, _ribThk, _depth, _patternAngle, _topMargin, _botMargin;

        public ISldWorks SwApp { get { return _swApp; } }
        public bool IsActive { get { return _isActive && !_wasClosed; } }
        public PMPHandler Handler { get { return _handler; } }
        public IPropertyManagerPage2 NativePage { get { return _page; } }

        /// <summary>Last parameters captured on OK.</summary>
        public GridParameters LastParameters { get; private set; }

        public GridPMPage(ISldWorks swApp)
        {
            _swApp = swApp;
        }

        /// <summary>Returns a plain C# GridParameters matching the default UI values.</summary>
        public GridParameters CreateDefaultParameters()
        {
            return new GridParameters
            {
                PatternType = PatternType.Hexagrid,
                Direction = GridDirection.CutPocket,
                PreviewMode = PreviewMode.FastLive,
                EvenSpacingAround = true,
                StaggerOddRows = true,
                PolygonSideMm = 40.0,
                OrthoSquare = true,
                OrthoHeightMm = 40.0,
                RibThicknessMm = 2.0,
                PocketDepthMm = 3.0,
                PatternAngleDeg = 0.0,
                TopMarginMm = 10.0,
                BottomMarginMm = 10.0,
                PreviewSketchOnly = false,
                SelectedFaces = new List<object>()
            };
        }

        internal void SetLastParameters(GridParameters p)
        {
            LastParameters = p;
        }

        private void Create(GridParameters initialParams, IModelDoc2 editDoc, IFeature editFeature, IMacroFeatureData editData)
        {
            _isActive = false;
            _wasClosed = false;
            _pinnedControls.Clear();

            GridParameters init = initialParams ?? CreateDefaultParameters();
            _handler = new PMPHandler(this, init, editDoc, editFeature, editData);
            _liveHandlerRef = _handler;

            int errors = 0;
            int options = (int)swPropertyManagerPageOptions_e.swPropertyManagerOptions_OkayButton
                        | (int)swPropertyManagerPageOptions_e.swPropertyManagerOptions_CancelButton;

            string title = editFeature != null ? ("Edit " + editFeature.Name) : "Grid Surface";
            _page = (IPropertyManagerPage2)_swApp.CreatePropertyManagerPage(title, options, _handler, ref errors);
            if (_page == null || errors != (int)swPropertyManagerPageStatus_e.swPropertyManagerPage_Okay)
            {
                System.Diagnostics.Debug.WriteLine("[GridSurfaceGen] CreatePropertyManagerPage failed, errors=" + errors);
                _page = null;
                return;
            }
            _livePageRef = _page;

            const int ctrlOpts = (int)swAddControlOptions_e.swControlOptions_Enabled
                               | (int)swAddControlOptions_e.swControlOptions_Visible;
            const int grpOpts = (int)swAddGroupBoxOptions_e.swGroupBoxOptions_Expanded
                              | (int)swAddGroupBoxOptions_e.swGroupBoxOptions_Visible;

            // --- 1. Preview ---
            var grpPreview = (IPropertyManagerPageGroup)_page.AddGroupBox(GroupPreviewId, "Preview", grpOpts);
            _pinnedControls.Add(grpPreview);
            short y = FirstRowTop;

            _previewStatus = (IPropertyManagerPageLabel)grpPreview.AddControl2(PreviewStatusId,
                (short)swPropertyManagerPageControlType_e.swControlType_Label,
                "Preview: live OpenGL (status in bottom bar)", (short)swPropertyManagerPageControlLeftAlign_e.swControlAlign_LeftEdge,
                ctrlOpts, "Instant OpenGL preview; cell count and timing appear in the SolidWorks status bar");
            PositionControl((IPropertyManagerPageControl)_previewStatus, 0, 100, y);
            y += (short)(RowHeight - 2);

            _previewModeCombo = AddLabeledCombo(grpPreview, PreviewModeId, "Preview mode",
                "Select preview mode (Fast preview uses live OpenGL lines)",
                new[] { "Fast preview (live)", "3D sketch only", "Off" }, y);
            _previewModeCombo.CurrentSelection = (short)init.PreviewMode;
            y += RowHeight;

            _refreshBtn = (IPropertyManagerPageButton)grpPreview.AddControl2(RefreshBtnId,
                (short)swPropertyManagerPageControlType_e.swControlType_Button,
                "Refresh preview now", (short)swPropertyManagerPageControlLeftAlign_e.swControlAlign_LeftEdge,
                ctrlOpts, "Force an immediate OpenGL preview refresh");
            PositionControl((IPropertyManagerPageControl)_refreshBtn, 0, 100, y);

            // --- 2. Faces ---
            var grpFaces = (IPropertyManagerPageGroup)_page.AddGroupBox(GroupFacesId, "Faces", grpOpts);
            _pinnedControls.Add(grpFaces);
            _selFace = (IPropertyManagerPageSelectionbox)grpFaces.AddControl2(SelFaceId,
                (short)swPropertyManagerPageControlType_e.swControlType_Selectionbox,
                "Conical / cylindrical faces", (short)swPropertyManagerPageControlLeftAlign_e.swControlAlign_LeftEdge,
                ctrlOpts, "Select one or more conical or cylindrical faces (full 360 deg or split)");
            _selFace.Height = 45;
            _selFace.SingleEntityOnly = false;
            _selFace.AllowMultipleSelectOfSameEntity = false;
            _selFace.Mark = FaceSelMark;
            _selFace.SetSelectionFilters(new int[] { (int)swSelectType_e.swSelFACES });

            // --- 3. Mode ---
            var grpMode = (IPropertyManagerPageGroup)_page.AddGroupBox(GroupModeId, "Mode", grpOpts);
            _pinnedControls.Add(grpMode);
            y = FirstRowTop;
            _directionCombo = AddLabeledCombo(grpMode, DirectionId, "Operation",
                "Cut pockets into the face, add raised ribs, or create a 3D sketch only",
                new[] { "Cut Pocket", "Add Rib", "3D Sketch Only" }, y);
            _directionCombo.CurrentSelection = (short)init.Direction;

            // --- 4. Mapping ---
            var grpMapping = (IPropertyManagerPageGroup)_page.AddGroupBox(GroupMappingId, "Mapping", grpOpts);
            _pinnedControls.Add(grpMapping);
            y = FirstRowTop;
            _mappingCombo = AddLabeledCombo(grpMapping, MappingId, "Surface mapping",
                "Parameterization method used to map grid cells onto the selected face",
                new[] { "Analytical Cone / Cylinder" }, y);
            y += RowHeight;

            _evenSpacingCheck = AddCheck(grpMapping, EvenSpacingId, "Even spacing around",
                "Distribute circumferential cells evenly across full 360 deg faces", init.EvenSpacingAround, y);
            y += (short)(RowHeight - 2);

            _staggerRowsCheck = AddCheck(grpMapping, StaggerRowsId, "Mirror / stagger odd rows",
                "Stagger odd axial rows by half a cell width (Hexagrid / Isogrid)", init.StaggerOddRows, y);

            // --- 5. Layout ---
            var grpLayout = (IPropertyManagerPageGroup)_page.AddGroupBox(GroupLayoutId, "Layout", grpOpts);
            _pinnedControls.Add(grpLayout);
            y = FirstRowTop;

            _patternCombo = AddLabeledCombo(grpLayout, PatternId, "Layout",
                "Grid cell pattern (Hexagrid, Isogrid, or Orthogrid)",
                new[] { "Hexagrid", "Isogrid", "Orthogrid" }, y);
            _patternCombo.CurrentSelection = (short)init.PatternType;
            y += RowHeight;

            // Length boxes: SolidWorks API values are in metres (document units shown in the UI).
            _polygonSide = AddLabeledNumber(grpLayout, PolygonSideId, "Polygon side",
                "Regular polygon side length (or Orthogrid cell width)",
                swNumberboxUnitType_e.swNumberBox_Length, 0.001, 2.0, init.PolygonSideMm / 1000.0, 0.005, y);
            y += RowHeight;

            _orthoSquareCheck = AddCheck(grpLayout, OrthoSquareId, "Square cells (Orthogrid)",
                "When checked, Orthogrid uses height = width (square cells)", init.OrthoSquare, y);
            y += (short)(RowHeight - 2);

            _orthoHeight = AddLabeledNumber(grpLayout, OrthoHeightId, "Ortho height",
                "Orthogrid axial cell height when Square cells is unchecked",
                swNumberboxUnitType_e.swNumberBox_Length, 0.001, 2.0, init.OrthoHeightMm / 1000.0, 0.005, y, out _orthoHeightLabel);
            y += RowHeight;

            _ribThk = AddLabeledNumber(grpLayout, RibThkId, "Rib thickness",
                "Uniform physical thickness of the ribs between adjacent cells",
                swNumberboxUnitType_e.swNumberBox_Length, 0.0001, 0.5, init.RibThicknessMm / 1000.0, 0.0005, y);
            y += RowHeight;

            _depth = AddLabeledNumber(grpLayout, DepthId, "Depth / height",
                "Pocket cut depth or raised rib height",
                swNumberboxUnitType_e.swNumberBox_Length, 0.0001, 0.5, init.PocketDepthMm / 1000.0, 0.0005, y);
            y += RowHeight;

            // Angle box: SolidWorks API values are in radians (degrees shown in the UI).
            _patternAngle = AddLabeledNumber(grpLayout, PatternAngleId, "Pattern angle",
                "Rotate the grid pattern in developed space (-180 to 180 deg; 30 deg = flat-top hex)",
                swNumberboxUnitType_e.swNumberBox_Angle, -Math.PI, Math.PI, init.PatternAngleDeg * Math.PI / 180.0, 5.0 * Math.PI / 180.0, y);
            y += RowHeight;

            _topMargin = AddLabeledNumber(grpLayout, TopMarginId, "Top margin",
                "Unpatterned axial margin at the top edge of the face",
                swNumberboxUnitType_e.swNumberBox_Length, 0.0, 1.0, init.TopMarginMm / 1000.0, 0.001, y);
            y += RowHeight;

            _botMargin = AddLabeledNumber(grpLayout, BotMarginId, "Bottom margin",
                "Unpatterned axial margin at the bottom edge of the face",
                swNumberboxUnitType_e.swNumberBox_Length, 0.0, 1.0, init.BottomMarginMm / 1000.0, 0.001, y);

            UpdateOrthoControlsVisibility(init.PatternType, init.OrthoSquare);
        }

        private static void PositionControl(IPropertyManagerPageControl ctrl, short left, short width, short top)
        {
            ctrl.Left = left;
            ctrl.Width = width;
            ctrl.Top = top;
        }

        private IPropertyManagerPageLabel AddSideLabel(IPropertyManagerPageGroup grp, int controlId,
                                                       string caption, string tip, short rowTop)
        {
            var lbl = (IPropertyManagerPageLabel)grp.AddControl2(LabelIdOffset + controlId,
                (short)swPropertyManagerPageControlType_e.swControlType_Label,
                caption, (short)swPropertyManagerPageControlLeftAlign_e.swControlAlign_LeftEdge,
                (int)swAddControlOptions_e.swControlOptions_Enabled | (int)swAddControlOptions_e.swControlOptions_Visible, tip);
            PositionControl((IPropertyManagerPageControl)lbl, LabelLeft, LabelWidth, (short)(rowTop + 2));
            _pinnedControls.Add(lbl);
            return lbl;
        }

        private IPropertyManagerPageCombobox AddLabeledCombo(IPropertyManagerPageGroup grp, int id,
                                                             string labelCaption, string tip, string[] items, short rowTop)
        {
            AddSideLabel(grp, id, labelCaption, tip, rowTop);

            var cb = (IPropertyManagerPageCombobox)grp.AddControl2(id,
                (short)swPropertyManagerPageControlType_e.swControlType_Combobox,
                labelCaption, (short)swPropertyManagerPageControlLeftAlign_e.swControlAlign_LeftEdge,
                (int)swAddControlOptions_e.swControlOptions_Enabled | (int)swAddControlOptions_e.swControlOptions_Visible, tip);
            PositionControl((IPropertyManagerPageControl)cb, ControlLeft, ControlWidth, rowTop);
            cb.AddItems(items);
            cb.CurrentSelection = 0;
            return cb;
        }

        private static IPropertyManagerPageCheckbox AddCheck(IPropertyManagerPageGroup grp, int id,
                                                             string caption, string tip, bool isChecked, short rowTop)
        {
            var chk = (IPropertyManagerPageCheckbox)grp.AddControl2(id,
                (short)swPropertyManagerPageControlType_e.swControlType_Checkbox,
                caption, (short)swPropertyManagerPageControlLeftAlign_e.swControlAlign_LeftEdge,
                (int)swAddControlOptions_e.swControlOptions_Enabled | (int)swAddControlOptions_e.swControlOptions_Visible, tip);
            PositionControl((IPropertyManagerPageControl)chk, 0, 100, rowTop);
            chk.Checked = isChecked;
            return chk;
        }

        private IPropertyManagerPageNumberbox AddLabeledNumber(IPropertyManagerPageGroup grp, int id,
                                                               string labelCaption, string tip,
                                                               swNumberboxUnitType_e unit, double min, double max,
                                                               double def, double inc, short rowTop)
        {
            IPropertyManagerPageLabel unusedLabel;
            return AddLabeledNumber(grp, id, labelCaption, tip, unit, min, max, def, inc, rowTop, out unusedLabel);
        }

        private IPropertyManagerPageNumberbox AddLabeledNumber(IPropertyManagerPageGroup grp, int id,
                                                               string labelCaption, string tip,
                                                               swNumberboxUnitType_e unit, double min, double max,
                                                               double def, double inc, short rowTop,
                                                               out IPropertyManagerPageLabel label)
        {
            label = AddSideLabel(grp, id, labelCaption, tip, rowTop);

            var nb = (IPropertyManagerPageNumberbox)grp.AddControl2(id,
                (short)swPropertyManagerPageControlType_e.swControlType_Numberbox,
                labelCaption, (short)swPropertyManagerPageControlLeftAlign_e.swControlAlign_LeftEdge,
                (int)swAddControlOptions_e.swControlOptions_Enabled | (int)swAddControlOptions_e.swControlOptions_Visible, tip);
            PositionControl((IPropertyManagerPageControl)nb, ControlLeft, ControlWidth, rowTop);
            nb.SetRange2((int)unit, min, max, true, inc, inc * 10, inc / 10);
            nb.Value = def;
            return nb;
        }

        /// <summary>
        /// Shows Orthogrid-specific controls only when Pattern == Orthogrid (and Ortho height only when
        /// Square cells is unchecked). Uses cached C# state only; never reads back from COM controls.
        /// </summary>
        public void UpdateOrthoControlsVisibility(PatternType pattern, bool orthoSquare)
        {
            if (_wasClosed || _page == null) return;

            bool showOrtho = (pattern == PatternType.Orthogrid);
            bool showOrthoHeight = showOrtho && !orthoSquare;

            SetControlVisible(_orthoSquareCheck as IPropertyManagerPageControl, showOrtho);
            SetControlVisible(_orthoHeightLabel as IPropertyManagerPageControl, showOrthoHeight);
            SetControlVisible(_orthoHeight as IPropertyManagerPageControl, showOrthoHeight);
        }

        private static void SetControlVisible(IPropertyManagerPageControl ctrl, bool visible)
        {
            if (ctrl == null) return;
            try
            {
                ctrl.Visible = visible;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("[GridSurfaceGen] SetControlVisible failed: " + ex.Message);
            }
        }

        public void SetActive(bool active)
        {
            _isActive = active && !_wasClosed && _page != null;
        }

        public void SetPreviewStatus(string text)
        {
            string msg = text ?? string.Empty;
            System.Diagnostics.Debug.WriteLine("[GridSurfaceGen] " + msg);
            try
            {
                var frame = _swApp != null ? _swApp.Frame() as IFrame : null;
                if (frame != null)
                    frame.SetStatusBarText("GridSurfaceGen: " + msg);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("[GridSurfaceGen] SetStatusBarText failed: " + ex.Message);
            }
        }

        public void Show()
        {
            if (_page != null || _handler != null)
                Cleanup();

            Create(null, null, null, null);
            if (_page == null) return;

            _isActive = false;
            _page.Show2(0);
        }

        /// <summary>Opens the PropertyManager Page pre-populated to edit an existing GridMacroFeature.</summary>
        public void ShowForEdit(IModelDoc2 editDoc, IFeature editFeature, IMacroFeatureData editData, GridParameters initialParams)
        {
            if (_page != null || _handler != null)
                Cleanup();

            if (editDoc != null && initialParams != null)
            {
                editDoc.ClearSelection2(true);
                if (initialParams.SelectedFaces != null)
                {
                    foreach (object fo in initialParams.SelectedFaces)
                    {
                        var ent = fo as IEntity;
                        if (ent != null)
                            ent.SelectByMark(true, FaceSelMark);
                    }
                }
            }

            Create(initialParams, editDoc, editFeature, editData);
            if (_page == null)
            {
                if (editData != null)
                {
                    try { editData.ReleaseSelectionAccess(); }
                    catch { }
                }
                return;
            }

            _isActive = false;
            _page.Show2(0);
        }

        /// <summary>Clears any leftover preview graphics and marks the page inactive.</summary>
        public void Cleanup()
        {
            _isActive = false;
            if (_handler != null)
            {
                try { _handler.ClearPreview(true); }
                catch { }
            }
        }

        /// <summary>Called at the very end of AfterClose to release stale COM control/page references.</summary>
        public void MarkClosed()
        {
            _isActive = false;
            _wasClosed = true;
            _previewStatus = null;
            _previewModeCombo = null;
            _refreshBtn = null;
            _selFace = null;
            _directionCombo = null;
            _mappingCombo = null;
            _evenSpacingCheck = null;
            _staggerRowsCheck = null;
            _patternCombo = null;
            _orthoSquareCheck = null;
            _orthoHeightLabel = null;
            _polygonSide = null;
            _orthoHeight = null;
            _ribThk = null;
            _depth = null;
            _patternAngle = null;
            _topMargin = null;
            _botMargin = null;
            _page = null;
        }

        /// <summary>Reads only the selected faces from the active document's SelectionManager (never touches PMP COM controls).</summary>
        public void ReadSelectedFacesInto(GridParameters p)
        {
            if (p == null) return;
            p.SelectedFaces = new List<object>();
            p.SelectedFace = null;
            p.SelectedFaceCount = 0;

            var model = _swApp != null ? _swApp.ActiveDoc as IModelDoc2 : null;
            var selMgr = model != null ? model.SelectionManager as ISelectionMgr : null;
            if (selMgr == null) return;

            int count = selMgr.GetSelectedObjectCount2(FaceSelMark);
            p.SelectedFaceCount = count;
            for (int i = 1; i <= count; i++)
            {
                object f = selMgr.GetSelectedObject6(i, FaceSelMark);
                if (f != null) p.SelectedFaces.Add(f);
            }
            if (p.SelectedFaces.Count > 0)
                p.SelectedFace = p.SelectedFaces[0];
        }
    }
}
