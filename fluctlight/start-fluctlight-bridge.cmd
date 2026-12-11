@echo off
setlocal
rem RealNPCs' FluctlightDB bridge: start it before the game and leave this window open (it keeps the memories archive;
rem close the window to stop it). Needs install-fluctlight.cmd run once first. Extra arguments pass through:
rem   --port 8793   --data "D:\somewhere\fluctlight-brain"
set FL_HOME=%~dp0
set FL_HOME=%FL_HOME:~0,-1%
if not exist "%FL_HOME%\venv\Scripts\python.exe" (
  echo The FluctlightDB bridge isn't set up in this folder yet: run install-fluctlight.cmd here once, then this.
  pause
  exit /b 1
)
title RealNPCs FluctlightDB bridge
"%FL_HOME%\venv\Scripts\python.exe" -I "%FL_HOME%\fluctlight_bridge.py" %*
if errorlevel 1 pause
