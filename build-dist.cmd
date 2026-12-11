@echo off
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0build-dist.ps1" %*
