@echo off
rem Builds AddPigments.exe with the C# compiler included in Windows (.NET Framework 4); nothing to install.
cd /d "%~dp0"
if not exist "Add Pigments" mkdir "Add Pigments"
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /optimize+ /out:"Add Pigments\AddPigments.exe" /r:System.Windows.Forms.dll /r:System.Drawing.dll AddPigments.cs
if errorlevel 1 pause & exit /b 1
copy /y "Add Pigments.jsx" "Add Pigments\Add Pigments.jsx" >nul
copy /y "README.md" "Add Pigments\README.md" >nul
copy /y "LICENSE" "Add Pigments\LICENSE" >nul
echo Done: folder "Add Pigments"
