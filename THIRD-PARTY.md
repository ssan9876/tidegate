# Third-party components

The packages include these, unmodified. Everything else is built from this repository.

| Component | License |
| --- | --- |
| .NET runtime, ASP.NET Core, WPF, Microsoft.Extensions, Microsoft.Data.Sqlite | MIT |
| SQLitePCLRaw | Apache-2.0 |
| SQLite | public domain |

## Files under Microsoft's own terms

The Windows package includes the .NET runtime, so that nothing else has to be installed. According to
[Microsoft's list](https://github.com/dotnet/core/blob/main/license-information-windows.md), these runtime files are not
under an open source license:

- [.NET Library License](https://dotnet.microsoft.com/dotnet_library_license.htm): `coreclr.dll`,
  `Microsoft.DiaSymReader.Native.*.dll`, `PresentationNative_cor3.dll`, `vcruntime140_cor3.dll`, `wpfgfx_cor3.dll`
- [Windows SDK License](https://learn.microsoft.com/legal/windows-sdk/license): `D3DCompiler_47_cor3.dll`

They are Microsoft's unmodified files and are never signed by this project.
