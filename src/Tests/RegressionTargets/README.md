# Regression targets

Small "shop" apps that RemoteNET gets injected into by `src/Tests/RemoteNET.RegressionTests`.

| Target | Runtime | What it exercises |
|---|---|---|
| `NetFrameworkShop` | .NET Framework 4.8, x64 | Framework diver, managed heap/types |
| `Net10Shop` | .NET 10, x64 | Modern .NET diver selection, managed heap/types |
| `MsvcShop` | Native MSVC C++ (`/GR`, RTTI on), x64 | Runtime hosting in a native process, RTTI type discovery, vftable heap scan, native calls |

The two managed targets share `Shared/ShopModel.cs`. All targets build into
`src/dist/RegressionTargets/<Configuration>/<Name>/` and print `REMOTENET_TARGET_READY` once their
objects exist. They exit on their own after 15 minutes as a safety net.

## Running locally

From `src`, after building RemoteNET itself (see the main README):

```powershell
dotnet build Tests\RegressionTargets\NetFrameworkShop\NetFrameworkShop.csproj -c Debug
dotnet build Tests\RegressionTargets\Net10Shop\Net10Shop.csproj -c Debug
msbuild Tests\RegressionTargets\MsvcShop\MsvcShop.vcxproj /p:Configuration=Debug /p:Platform=x64
msbuild Tests\RemoteNET.RegressionTests\RemoteNET.RegressionTests.csproj /restore /p:Configuration=Debug /p:BuildProjectReferences=false
dotnet test Tests\RemoteNET.RegressionTests\RemoteNET.RegressionTests.csproj -c Debug --no-build
```

Use `--filter TestCategory=Msvc` (or `NetFramework`, `Net10`) to run one target only.
The tests expect the exact data built by the targets. If you change a target, update the test that checks it.
