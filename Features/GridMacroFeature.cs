using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using GridSurfaceGen.Builder;
using GridSurfaceGen.Models;
using GridSurfaceGen.UI;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidWorks.Interop.swpublished;

namespace GridSurfaceGen.Features
{
    /// <summary>
    /// Editable MacroFeature storing all GridSurfaceGen parameters and selected face(s) in the
    /// FeatureManager tree. Replaces Imported1 + Body-Delete/Keep with a native parametric feature.
    /// </summary>
    [ComVisible(true)]
    [Guid(FeatureGuid)]
    [ProgId(FeatureProgId)]
    [ClassInterface(ClassInterfaceType.AutoDispatch)]
    public class GridMacroFeature : ISwComFeature
    {
        public const string FeatureGuid = "5e5eed4a-3810-4e4b-a6ac-bee73f7e7273";
        public const string FeatureProgId = "GridSurfaceGen.GridMacroFeature";
        public const string FeatureBaseName = "GridSurface";

        private static readonly string BuildLogPath =
            System.Environment.ExpandEnvironmentVariables(@"%USERPROFILE%\Desktop\GridSurfaceGen_build.log");

        // Parameter names persisted on IMacroFeatureData
        private const string P_PatternType = "PatternType";
        private const string P_Direction = "Direction";
        private const string P_PolygonSideMm = "PolygonSideMm";
        private const string P_PatternAngleDeg = "PatternAngleDeg";
        private const string P_RibThicknessMm = "RibThicknessMm";
        private const string P_DepthMm = "DepthMm";
        private const string P_TopMarginMm = "TopMarginMm";
        private const string P_BottomMarginMm = "BottomMarginMm";
        private const string P_StaggerOddRows = "StaggerOddRows";
        private const string P_EvenSpacingAround = "EvenSpacingAround";
        private const string P_OrthoSquare = "OrthoSquare";
        private const string P_OrthoHeightMm = "OrthoHeightMm";

        // Strong reference keeps the edit PropertyManagerPage alive while SolidWorks displays it.
        private static GridPMPage _activeEditPage;

        public GridMacroFeature() { }

        private static void LogBuild(string msg)
        {
            string line = string.Format("{0:HH:mm:ss.fff} [GridMacroFeature] {1}", DateTime.Now, msg);
            Debug.WriteLine(line);
            try
            {
                File.AppendAllText(BuildLogPath, line + System.Environment.NewLine);
            }
            catch
            {
                // Never disrupt SolidWorks rebuild with a log write failure.
            }
        }

        #region ISwComFeature

        public object Regenerate(object app, object modelDoc, object feature)
        {
            string featName = "(unknown)";
            try
            {
                var swApp = app as ISldWorks;
                var doc = modelDoc as IModelDoc2;
                var feat = feature as IFeature;
                if (feat != null) featName = feat.Name;

                LogBuild("========== Regenerate ENTER: '" + featName + "' ==========");

                if (swApp == null || doc == null || feat == null)
                {
                    LogBuild("Regenerate ABORT: invalid arguments.");
                    return "GridMacroFeature.Regenerate: invalid arguments.";
                }

                var data = feat.GetDefinition() as IMacroFeatureData;
                if (data == null)
                {
                    LogBuild("Regenerate ABORT: MacroFeatureData unavailable.");
                    return "GridMacroFeature.Regenerate: MacroFeatureData unavailable.";
                }

                int editBodiesCount = -1;
                bool multiBodyConsume = false;
                try { editBodiesCount = data.GetEditBodiesCount(); } catch { }
                try { multiBodyConsume = data.EnableMultiBodyConsume; } catch { }

                IBody2 editBody;
                GridParameters p = ReadParameters(data, out editBody);
                LogBuild(string.Format(
                    "Params: pattern={0} dir={1} side={2:F2}mm angle={3:F1}deg rib={4:F2}mm depth={5:F2}mm top={6:F1}mm bot={7:F1}mm stagger={8} faces={9} editBodiesCount={10} multiBodyConsume={11} editBody='{12}' (faces={13})",
                    p.PatternType, p.Direction, p.PolygonSideMm, p.PatternAngleDeg,
                    p.RibThicknessMm, p.PocketDepthMm, p.TopMarginMm, p.BottomMarginMm,
                    p.StaggerOddRows, p.SelectedFaceCount, editBodiesCount, multiBodyConsume,
                    editBody != null ? editBody.Name : "null",
                    editBody != null ? editBody.GetFaceCount() : -1));

                if (p.SelectedFaceCount == 0)
                {
                    LogBuild("Regenerate ABORT: no target face stored on feature.");
                    return "GridSurface: no target face stored on feature.";
                }

                var builder = new GridSolidWorksBuilder(swApp);
                string err;
                IBody2 result = builder.BuildSolidBodyInMemory(doc, p, editBody, out err);
                if (result == null)
                {
                    string msg = string.IsNullOrEmpty(err) ? "GridSurface rebuild failed." : err;
                    LogBuild("Regenerate EXIT (FAILED): " + msg);
                    return msg;
                }

                // Verify body validity right before assigning IDs and returning.
                int resFaces = result.GetFaceCount();
                IFaultEntity faults = result.Check3;
                int faultCount = faults != null ? faults.Count : 0;
                LogBuild(string.Format("Result body pre-ID check: type={0}, faces={1}, Check3.faultCount={2}",
                    result.GetType(), resFaces, faultCount));
                if (resFaces <= 0 || faultCount > 0)
                {
                    string msg = string.Format("GridSurface rebuild produced invalid body (faces={0}, faults={1}).", resFaces, faultCount);
                    LogBuild("Regenerate EXIT (INVALID BODY): " + msg);
                    return msg;
                }

                // Assign unique Face and Edge User IDs so SolidWorks accepts the regenerated body.
                int needFacesBefore = 0, needEdgesBefore = 0;
                int needFacesAfter = 0, needEdgesAfter = 0;
                int assignedFaces = 0, failedFaces = 0;
                int assignedEdges = 0, failedEdges = 0;

                try
                {
                    data.GetEntitiesNeedUserIdCount((Body2)result, out needFacesBefore, out needEdgesBefore);
                    object facesObj, edgesObj;
                    data.GetEntitiesNeedUserId(result, out facesObj, out edgesObj);

                    int nextFaceId = 1;
                    var faceArr = facesObj as object[];
                    if (faceArr != null)
                    {
                        foreach (object fObj in faceArr)
                        {
                            var f = fObj as Face2;
                            if (f == null) continue;
                            if (data.SetFaceUserId(f, nextFaceId++, 0))
                                assignedFaces++;
                            else
                                failedFaces++;
                        }
                    }

                    int nextEdgeId = 1;
                    var edgeArr = edgesObj as object[];
                    if (edgeArr != null)
                    {
                        foreach (object eObj in edgeArr)
                        {
                            var e = eObj as Edge;
                            if (e == null) continue;
                            if (data.SetEdgeUserId(e, nextEdgeId++, 0))
                                assignedEdges++;
                            else
                                failedEdges++;
                        }
                    }

                    data.GetEntitiesNeedUserIdCount((Body2)result, out needFacesAfter, out needEdgesAfter);
                }
                catch (Exception idEx)
                {
                    LogBuild("WARNING during UserId assignment: " + idEx);
                }

                LogBuild(string.Format(
                    "UserId assignment: faces need={0}->{1} (ok={2}, fail={3}); edges need={4}->{5} (ok={6}, fail={7})",
                    needFacesBefore, needFacesAfter, assignedFaces, failedFaces,
                    needEdgesBefore, needEdgesAfter, assignedEdges, failedEdges));

                LogBuild(string.Format("========== Regenerate EXIT (OK): '{0}', faces={1}, Check3={2} ==========",
                    featName, resFaces, faultCount));

                // Return the validated body directly — never call CreateFeatureFromBody3 or InsertDeleteBody2 here.
                return result;
            }
            catch (Exception ex)
            {
                LogBuild("Regenerate EXCEPTION on '" + featName + "': " + ex);
                return "GridSurface rebuild error: " + ex.Message;
            }
        }

        public object Edit(object app, object modelDoc, object feature)
        {
            try
            {
                var swApp = app as ISldWorks;
                var doc = modelDoc as IModelDoc2;
                var feat = feature as IFeature;
                if (swApp == null || doc == null || feat == null)
                    return false;

                var data = feat.GetDefinition() as IMacroFeatureData;
                if (data == null)
                    return false;

                if (!data.AccessSelections(doc, null))
                {
                    LogBuild("Edit: AccessSelections returned false on '" + feat.Name + "'.");
                    return false;
                }

                IBody2 editBody;
                GridParameters p = ReadParameters(data, out editBody);
                LogBuild("Edit ENTER: '" + feat.Name + "' (faces=" + p.SelectedFaceCount + ")");

                if (_activeEditPage != null)
                    _activeEditPage.Cleanup();

                _activeEditPage = new GridPMPage(swApp);
                _activeEditPage.ShowForEdit(doc, feat, data, p);
                return true;
            }
            catch (Exception ex)
            {
                LogBuild("Edit EXCEPTION: " + ex);
                return false;
            }
        }

        public object Security(object app, object modelDoc, object feature)
        {
            return (int)swMacroFeatureSecurityOptions_e.swMacroFeatureSecurityByDefault;
        }

        #endregion

        #region Insert & Parameter Serialization

        public static IFeature Insert(ISldWorks app, IModelDoc2 doc, GridParameters p, out string errorMsg)
        {
            errorMsg = null;
            if (app == null || doc == null || p == null)
            {
                errorMsg = "Invalid arguments for MacroFeature insertion.";
                return null;
            }

            List<IFace2> faces = CollectFaces(p);
            if (faces.Count == 0)
            {
                errorMsg = "No face selected.";
                return null;
            }

            IBody2 editBody = faces[0].GetBody() as IBody2;
            if (editBody == null)
            {
                errorMsg = "Selected face has no parent solid body.";
                return null;
            }

            LogBuild(string.Format("Insert ENTER: faces={0}, editBody='{1}' (faces={2}), pattern={3}, dir={4}, side={5:F2}mm",
                faces.Count, editBody.Name, editBody.GetFaceCount(), p.PatternType, p.Direction, p.PolygonSideMm));

            // Pre-select the target face(s) so InsertMacroFeature3 captures them in IMacroFeatureData.
            doc.ClearSelection2(true);
            int selectedCount = 0;
            foreach (IFace2 f in faces)
            {
                var ent = f as IEntity;
                if (ent != null && ent.SelectByMark(true, GridPMPage.FaceSelMark))
                    selectedCount++;
            }
            if (selectedCount == 0)
            {
                errorMsg = "Failed to select target face(s) for MacroFeature insertion.";
                LogBuild("Insert ABORT: " + errorMsg);
                return null;
            }

            string[] paramNames =
            {
                P_PatternType,
                P_Direction,
                P_PolygonSideMm,
                P_PatternAngleDeg,
                P_RibThicknessMm,
                P_DepthMm,
                P_TopMarginMm,
                P_BottomMarginMm,
                P_StaggerOddRows,
                P_EvenSpacingAround,
                P_OrthoSquare,
                P_OrthoHeightMm
            };

            int[] paramTypes =
            {
                (int)swMacroFeatureParamType_e.swMacroFeatureParamTypeInteger,
                (int)swMacroFeatureParamType_e.swMacroFeatureParamTypeInteger,
                (int)swMacroFeatureParamType_e.swMacroFeatureParamTypeDouble,
                (int)swMacroFeatureParamType_e.swMacroFeatureParamTypeDouble,
                (int)swMacroFeatureParamType_e.swMacroFeatureParamTypeDouble,
                (int)swMacroFeatureParamType_e.swMacroFeatureParamTypeDouble,
                (int)swMacroFeatureParamType_e.swMacroFeatureParamTypeDouble,
                (int)swMacroFeatureParamType_e.swMacroFeatureParamTypeDouble,
                (int)swMacroFeatureParamType_e.swMacroFeatureParamTypeInteger,
                (int)swMacroFeatureParamType_e.swMacroFeatureParamTypeInteger,
                (int)swMacroFeatureParamType_e.swMacroFeatureParamTypeInteger,
                (int)swMacroFeatureParamType_e.swMacroFeatureParamTypeDouble
            };

            string[] paramValues =
            {
                ((int)p.PatternType).ToString(CultureInfo.InvariantCulture),
                ((int)p.Direction).ToString(CultureInfo.InvariantCulture),
                p.PolygonSideMm.ToString("R", CultureInfo.InvariantCulture),
                p.PatternAngleDeg.ToString("R", CultureInfo.InvariantCulture),
                p.RibThicknessMm.ToString("R", CultureInfo.InvariantCulture),
                p.PocketDepthMm.ToString("R", CultureInfo.InvariantCulture),
                p.TopMarginMm.ToString("R", CultureInfo.InvariantCulture),
                p.BottomMarginMm.ToString("R", CultureInfo.InvariantCulture),
                (p.StaggerOddRows ? 1 : 0).ToString(CultureInfo.InvariantCulture),
                (p.EvenSpacingAround ? 1 : 0).ToString(CultureInfo.InvariantCulture),
                (p.OrthoSquare ? 1 : 0).ToString(CultureInfo.InvariantCulture),
                p.OrthoHeightMm.ToString("R", CultureInfo.InvariantCulture)
            };

            object[] editBodies = new object[] { editBody };

            IFeature feat = doc.FeatureManager.InsertMacroFeature3(
                FeatureBaseName,
                FeatureProgId,
                null,
                paramNames,
                paramTypes,
                paramValues,
                null,
                null,
                editBodies,
                null,
                (int)swMacroFeatureOptions_e.swMacroFeatureByDefault);

            doc.ClearSelection2(true);

            if (feat == null)
            {
                errorMsg = "InsertMacroFeature3 returned null. Ensure GridSurfaceGen.GridMacroFeature is COM-registered and check Desktop\\GridSurfaceGen_build.log.";
                LogBuild("Insert FAILED: " + errorMsg);
                return null;
            }

            LogBuild("Insert EXIT (OK): created feature '" + feat.Name + "'.");
            return feat;
        }

        public static GridParameters ReadParameters(IMacroFeatureData data, out IBody2 editBody)
        {
            editBody = null;
            var p = new GridParameters();

            int iv;
            double dv;

            data.GetIntegerByName(P_PatternType, out iv);
            p.PatternType = (PatternType)iv;

            data.GetIntegerByName(P_Direction, out iv);
            p.Direction = (GridDirection)iv;
            p.PreviewSketchOnly = (p.Direction == GridDirection.SketchOnly);

            data.GetDoubleByName(P_PolygonSideMm, out dv);
            if (dv > 0.0) p.PolygonSideMm = dv;

            data.GetDoubleByName(P_PatternAngleDeg, out dv);
            p.PatternAngleDeg = dv;

            data.GetDoubleByName(P_RibThicknessMm, out dv);
            if (dv >= 0.0) p.RibThicknessMm = dv;

            data.GetDoubleByName(P_DepthMm, out dv);
            if (dv > 0.0) p.PocketDepthMm = dv;

            data.GetDoubleByName(P_TopMarginMm, out dv);
            if (dv >= 0.0) p.TopMarginMm = dv;

            data.GetDoubleByName(P_BottomMarginMm, out dv);
            if (dv >= 0.0) p.BottomMarginMm = dv;

            data.GetIntegerByName(P_StaggerOddRows, out iv);
            p.StaggerOddRows = (iv != 0);

            data.GetIntegerByName(P_EvenSpacingAround, out iv);
            p.EvenSpacingAround = (iv != 0);

            // Backward-compatible reads for features created before rectangular Orthogrid existed.
            try
            {
                data.GetIntegerByName(P_OrthoSquare, out iv);
                p.OrthoSquare = (iv != 0);
            }
            catch { p.OrthoSquare = true; }

            try
            {
                data.GetDoubleByName(P_OrthoHeightMm, out dv);
                if (dv > 0.0) p.OrthoHeightMm = dv;
            }
            catch { p.OrthoHeightMm = p.PolygonSideMm; }

            // Extract stored faces
            object selObjs, selTypes, selMarks, drViews, compXforms;
            data.GetSelections3(out selObjs, out selTypes, out selMarks, out drViews, out compXforms);
            var arr = selObjs as object[];
            if (arr != null)
            {
                foreach (object obj in arr)
                {
                    var face = obj as IFace2;
                    if (face != null)
                        p.SelectedFaces.Add(face);
                }
            }
            p.SelectedFaceCount = p.SelectedFaces.Count;
            if (p.SelectedFaces.Count > 0)
                p.SelectedFace = p.SelectedFaces[0];

            // Extract stored edit body
            try
            {
                var ebArr = data.EditBodies as object[];
                if (ebArr != null && ebArr.Length > 0)
                    editBody = ebArr[0] as IBody2;
            }
            catch { }

            if (editBody == null && p.SelectedFace is IFace2)
                editBody = ((IFace2)p.SelectedFace).GetBody() as IBody2;

            return p;
        }

        public static void WriteParametersAndSelections(IMacroFeatureData data, GridParameters p)
        {
            data.SetIntegerByName(P_PatternType, (int)p.PatternType);
            data.SetIntegerByName(P_Direction, (int)p.Direction);
            data.SetDoubleByName(P_PolygonSideMm, p.PolygonSideMm);
            data.SetDoubleByName(P_PatternAngleDeg, p.PatternAngleDeg);
            data.SetDoubleByName(P_RibThicknessMm, p.RibThicknessMm);
            data.SetDoubleByName(P_DepthMm, p.PocketDepthMm);
            data.SetDoubleByName(P_TopMarginMm, p.TopMarginMm);
            data.SetDoubleByName(P_BottomMarginMm, p.BottomMarginMm);
            data.SetIntegerByName(P_StaggerOddRows, p.StaggerOddRows ? 1 : 0);
            data.SetIntegerByName(P_EvenSpacingAround, p.EvenSpacingAround ? 1 : 0);
            try { data.SetIntegerByName(P_OrthoSquare, p.OrthoSquare ? 1 : 0); } catch { }
            try { data.SetDoubleByName(P_OrthoHeightMm, p.OrthoHeightMm); } catch { }

            List<IFace2> faces = CollectFaces(p);
            if (faces.Count > 0)
            {
                var wrappers = new DispatchWrapper[faces.Count];
                var marks = new int[faces.Count];
                var drViews = new DispatchWrapper[faces.Count];
                for (int i = 0; i < faces.Count; i++)
                {
                    wrappers[i] = new DispatchWrapper(faces[i]);
                    marks[i] = GridPMPage.FaceSelMark;
                    drViews[i] = null;
                }
                data.SetSelections2(wrappers, marks, drViews);

                IBody2 editBody = faces[0].GetBody() as IBody2;
                if (editBody != null)
                    data.EditBodies = new object[] { editBody };
            }
        }

        internal static void ClearActiveEditPage()
        {
            _activeEditPage = null;
        }

        private static List<IFace2> CollectFaces(GridParameters p)
        {
            var list = new List<IFace2>();
            if (p.SelectedFaces != null && p.SelectedFaces.Count > 0)
            {
                foreach (object o in p.SelectedFaces)
                {
                    var f = o as IFace2;
                    if (f != null) list.Add(f);
                }
            }
            else if (p.SelectedFace is IFace2)
            {
                list.Add((IFace2)p.SelectedFace);
            }
            return list;
        }

        #endregion
    }
}
