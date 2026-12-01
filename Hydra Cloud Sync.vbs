Set objShell = CreateObject("WScript.Shell")
Set objFSO = CreateObject("Scripting.FileSystemObject")
strDir = objFSO.GetParentFolderName(WScript.ScriptFullName)
strElectron = strDir & "\node_modules\electron\dist\electron.exe"

extraArg = ""
If WScript.Arguments.Count > 0 Then
    extraArg = " " & WScript.Arguments(0)
End If

objShell.Run """" & strElectron & """ """ & strDir & """" & extraArg, 1, False
