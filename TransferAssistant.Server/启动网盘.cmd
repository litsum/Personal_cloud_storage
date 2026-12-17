@echo off
setlocal
pushd "%~dp0"
"%~dp0TransferAssistant.Server.exe" --lan
popd
pause
