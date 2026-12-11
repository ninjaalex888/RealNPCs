@echo off
setlocal
rem RealNPCs + FluctlightDB (optional): sets up the memory bridge in this folder. Everything goes under this folder (a Python
rem environment called venv, about 60 MB) and nothing else on the PC changes. Delete the folder to remove it all.
rem Needs Python 3.9 or newer from python.org (tick "Add python.exe to PATH" when installing it).
set FL_HOME=%~dp0
set FL_HOME=%FL_HOME:~0,-1%
set PYEXE=
where py >nul 2>nul && set PYEXE=py -3
if not defined PYEXE where python >nul 2>nul && set PYEXE=python
if not defined PYEXE (
  echo Python 3.9 or newer isn't installed, or isn't on the PATH: get it from python.org, then run this again.
  pause
  exit /b 1
)
%PYEXE% -m venv "%FL_HOME%\venv"
if errorlevel 1 ( echo Couldn't make the Python environment. & pause & exit /b 1 )
"%FL_HOME%\venv\Scripts\python.exe" -m pip install --upgrade pip
"%FL_HOME%\venv\Scripts\python.exe" -m pip install "fluctlightdb>=0.5.22,<0.6" "fluctlightdb-native>=0.5.22,<0.6"
if errorlevel 1 ( echo The install failed: check the internet connection and run this again. & pause & exit /b 1 )
"%FL_HOME%\venv\Scripts\python.exe" -c "import fluctlightdb.brain as b; b._require_native(); print('FluctlightDB is ready.')"
if errorlevel 1 ( echo FluctlightDB installed but its native part doesn't load. & pause & exit /b 1 )
echo.
echo Done. Before you play, run start-fluctlight-bridge.cmd and leave its window open, and set FluctlightMemory = true under [Mind] in RealNPCs.ini.
pause
