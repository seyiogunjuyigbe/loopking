@echo off
rem Builds dist\LoopKing.exe. Run from an x64 Native Tools prompt, with the .NET 10 SDK installed.
cd /d "%~dp0"
if not exist native mkdir native
if not exist obj mkdir obj
cl /nologo /O2 /std:c++17 /EHsc /MT /w /DNOMINMAX /D_USE_MATH_DEFINES /I..\third_party ^
  ..\core.cpp ..\third_party\single\RubberBandSingle.cpp ^
  /Foobj\ /LD /Fenative\loopcore.dll /link /DEF:core.def || exit /b 1
del native\loopcore.lib native\loopcore.exp 2>nul
dotnet publish app -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o dist || exit /b 1
echo Built %~dp0dist\LoopKing.exe
