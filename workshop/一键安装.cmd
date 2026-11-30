@echo off
chcp 65001 >nul
title The Escapists 2 - LAN Mod 安装
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1" %*
echo.
pause
