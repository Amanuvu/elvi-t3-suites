@echo off
cd /d "%~dp0"
echo Starting Elvi.QQSuite Daemon (http://127.0.0.1:18767/mcp)...
"%~dp0bin\Release\net10.0\Elvi.QQSuite.exe" --http
pause
