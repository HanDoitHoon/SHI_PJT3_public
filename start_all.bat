@echo off
chcp 65001 >nul
rem HoloClassroom: server + dashboard + wireless display receiver, each in its own window
cd /d "%~dp0Server"

start "holo server" cmd /k .venv\Scripts\python -m server.app --agent langgraph --llm ollama:exaone3.5:7.8b --llm-url http://100.102.86.81:11434
start "inspect dashboard" cmd /k .venv\Scripts\python -m tools.agent_dashboard --port 8767
start "" explorer.exe shell:AppsFolder\Microsoft.PPIProjection_cw5n1h2txyewy!Microsoft.PPIProjection

timeout /t 5 /nobreak >nul
start "" http://127.0.0.1:8767/inspect
