@echo off
chcp 65001 >nul
title The Escapists 2 - LAN Mod 卸载
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1" -Uninstall %*
echo.
pause
