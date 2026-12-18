# GridSurfaceGen

SolidWorks add-in (C#, .NET Framework 4.8, x64) for generating parametric Hexagrid / Isogrid / Orthogrid
patterns on cylindrical/conical faces. **Current state: scaffold only** – COM registration, CommandManager
button and PropertyManager page. Geometry generation is not implemented yet.

Add-in GUID: `{9f186aa6-c079-4c33-99b3-fa8de2758235}`

## Build & load

### Option A – Visual Studio (recommended)
1. Close SolidWorks. Run **Visual Studio as Administrator** (writes to `HKLM`).
2. Open `GridSurfaceGen.sln`, select **Debug | x64**, Build.
   The project has `RegisterForComInterop = true` for Debug, so VS registers the DLL automatically
   (equivalent to the regasm command below).
3. Start SolidWorks → *Tools ▸ Add-Ins* → tick **GridSurfaceGen**.

### Option B – manual regasm (64-bit, elevated prompt)
```bat
C:\Windows\Microsoft.NET\Framework64\v4.0.30319\RegAsm.exe /codebase "C:\path\to\GridSurfaceGen\bin\x64\Debug\GridSurfaceGen.dll"
```
Unregister:
```bat
C:\Windows\Microsoft.NET\Framework64\v4.0.30319\RegAsm.exe /unregister "C:\path\to\GridSurfaceGen\bin\x64\Debug\GridSurfaceGen.dll"
```
Use the **Framework64** RegAsm (not `Framework`), otherwise SolidWorks x64 will not find the add-in.
`/codebase` is needed because the assembly isn't in the GAC.

### Post-build note
For Release builds (no auto-registration) add this Post-build event in project properties:
```bat
"%windir%\Microsoft.NET\Framework64\v4.0.30319\RegAsm.exe" /codebase "$(TargetPath)"
```

## Debugging
Project ▸ Debug ▸ Start external program: `C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS\SLDWORKS.exe`.
Click **OK** in the Grid Surface page; values are logged via `Debug.WriteLine` (VS Output window).

## Notes
- Interop references use `Embed Interop Types = False`, `Copy Local = False`.
- Number boxes with length units take/return metres; `GridParameters` stores millimetres.
- The registry entries (`HKLM\SOFTWARE\SolidWorks\Addins\{GUID}`) are created by `[ComRegisterFunction]` in `Addin/SwAddin.cs`.
