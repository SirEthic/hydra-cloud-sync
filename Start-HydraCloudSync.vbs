Set objShell = CreateObject("WScript.Shell")
strDir = CreateObject("Scripting.FileSystemObject").GetParentFolderName(WScript.ScriptFullName)
objShell.Run "wscript.exe """ & strDir & "\Hydra Cloud Sync.vbs""", 0, False
