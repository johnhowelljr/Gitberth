@echo off
rem Gitberth's regression run on this PC (tests\regression\README.md): double-click it for everything, or give it
rem Run-Regression.ps1's options, e.g. Run-Regression.cmd -Quick, or -Groups "00 25" -Lanes 2.
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Run-Regression.ps1" %*
set rc=%errorlevel%
rem Started by a double-click, the window stays open to show how it ended.
if "%~1"=="" echo %cmdcmdline% | findstr /i /c:"%~nx0" >nul && pause
exit /b %rc%
