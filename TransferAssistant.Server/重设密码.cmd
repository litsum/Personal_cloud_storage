@echo off
setlocal
pushd "%~dp0"
set "DRIVE_PASSWORD="
"%~dp0TransferAssistant.Server.exe" --set-password
popd
pause
