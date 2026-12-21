#:package Tsinswreng.CsSh@0.3.0-alpha
#:property PublishAot=false
using System.Runtime.CompilerServices;
using Tsinswreng.CsSh;
using static Tsinswreng.CsSh.ShGlobal;
using CT = System.Threading.CancellationToken;

CT Ct = default;
var Root = FullPath(DirName(OwnPath()));
var CsVersion = Root/"CsVersion/proj/Tsinswreng.CsVersion/Tsinswreng.CsVersion.csproj";
if(!IsFile(CsVersion)){
	await Exe("git", ["-C", (string)Root, "submodule", "update", "--init", "--", "CsVersion"], Ct);
}
// 必須加 `--`：否則內層 dotnet 會把 `-f` 這類應用參數當成自己的選項。
var Result = await TryExe("dotnet", [(string)(Root/"TswgLib.Main.cs"), "--", .. args], Ct);
Environment.ExitCode = Result.ExitCode;

static string OwnPath([CallerFilePath] string CallerPath = ""){
	return CallerPath;
}
