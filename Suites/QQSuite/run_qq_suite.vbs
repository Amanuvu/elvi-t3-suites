Set WshShell = CreateObject("WScript.Shell")
Set fso = CreateObject("Scripting.FileSystemObject")
curDir = fso.GetParentFolderName(WScript.ScriptFullName)
WshShell.CurrentDirectory = curDir
WshShell.Run """" & curDir & "\bin\Release\net10.0\Elvi.QQSuite.exe"" --http", 0, False
