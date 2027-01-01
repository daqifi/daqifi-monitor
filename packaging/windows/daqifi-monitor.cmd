@echo off
rem The program itself runs as a service. This command changes its settings: run it as an administrator.
rem   daqifi-monitor --alerts
rem   daqifi-monitor --influx
rem   daqifi-monitor --mqtt
rem   daqifi-monitor --link https://monitor.example.com
if "%~1"=="--alerts" goto settings
if "%~1"=="--influx" goto settings
if "%~1"=="--mqtt" goto settings
if "%~1"=="--link" goto settings
"%~dp0program\Daqifi.Monitor.exe" %*
exit /b %errorlevel%

:settings
net session >nul 2>&1
if errorlevel 1 (
  echo Open the Command Prompt with "Run as administrator" for this.
  exit /b 1
)
"%~dp0program\Daqifi.Monitor.exe" %* --data "%ProgramData%\DAQiFi Monitor"
if errorlevel 1 exit /b %errorlevel%
net stop DAQiFiMonitor
net start DAQiFiMonitor
