#:package Tsinswreng.CsSh@0.3.0-alpha
#:package LibGit2Sharp@0.32.0
// 腳本用不到 AOT 發布；關掉可一併消掉 JsonSerializer（執行期反射版）的
// IL2026／IL3050 警告，免得有用戶以為這支腳本要 NativeAOT。
#:property PublishAot=false
#nullable enable
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using LibGit2Sharp;
using Tsinswreng.CsSh;
using static Tsinswreng.CsSh.ShGlobal;
using CT = System.Threading.CancellationToken;

// TswgLib 管理腳本（.NET 10 file-based app）。
//
// 由 TswgLib.csx 改寫而來：#r "nuget: ..." 換成 #:package、dotnet-script 的全局 Args 換成 args、
// CsxDir() 換成本檔的 ScriptDir()。後者是必要的：file-based app 的命令列裡只有使用者參數、
// 沒有 .cs 檔名，CsxDir() 會退回當前目錄，從別的目錄執行就會認錯根目錄。
//
// 用途：把「這次建置用了哪些庫、哪個提交」記成一份可重建的清單，
// 並按清單輸出源碼。
// 本腳本只管 TswgLib 本身與「產品倉 + TswgLib」的合成，不碰任何遠端倉庫的寫操作。
//
// 用法（在本目錄或任何目錄執行都一樣，路徑以腳本所在目錄為準）：
//   dotnet TswgLib.cs check [--lib <庫目錄名>] [--report-only]
//   dotnet TswgLib.cs ver-info [--out <檔案>]
//   dotnet TswgLib.cs archive --out <目錄>
//   dotnet TswgLib.cs bundle --product <產品倉根目錄> --out <目錄> [--product-manifest <檔案>] [--skip-check]
//   dotnet TswgLib.cs submod pull [--dry-run] [--stage]
//   dotnet TswgLib.cs submod add <目錄> [--dry-run] [--no-stage] [--allow-unpushed]
//   dotnet TswgLib.cs submod sync -f
//
// 各命令的產物：
//   check     只檢查，不寫檔。分節列出分支、未提交改動、落後、讀取失敗與非倉庫目錄；
//             有任何「髒 / 沒有上游 / 領先上游」就以退出碼 1 結束，當發版閘門用。
//   ver-info  不給 --out 時把清單 JSON 印到 stdout（不寫檔）；給 --out 才寫檔。
//   archive   輸出 <out>/TswgLib/<庫目錄>/... 與 <out>/manifest.json，不壓縮。
//   bundle    輸出 <out>/<產品名>-src.tar.gz（包外不另留清單）。
//             壓縮包內是 <產品名>/、TswgLib/<庫目錄>/、產品清單 manifest.json 與 TswgLib/manifest.json，不含任何 .git。
//   submod    管理 TswgLib 下的子倉庫；pull 同步、add 補註冊、sync 強制對齊遠端。
//             pull 與 add 預設都會寫檔，先用 --dry-run 看計畫；sync 必須帶 -f，
//             且會丟掉子倉的本地改動、未跟蹤檔案與本地未推送提交。
//
// 倉庫資訊一律經 LibGit2Sharp 讀取，不再靠解析 git 命令的輸出：
// 文字輸出會隨 git 版本與 locale 變，而我們要的分支、上游、領先/落後、標籤
// 在 LibGit2Sharp 裡都有結構化 API，錯誤也只在單一倉庫裡爆，不影響其他倉庫。

CT Ct = default;

var Cmd = args.Length > 0 ? args[0] : "Help";
var Rest = args.Skip(1).ToList();

switch(Cmd){
	case "check":
		await DoCheck(Rest, Ct);
		break;
	case "ver-info":
		await DoVerInfo(Rest, Ct);
		break;
	case "archive":
		await DoArchive(Rest, Ct);
		break;
	case "bundle":
		await DoBundle(Rest, Ct);
		break;
	case "submod":
		await DoSubmod(Rest, Ct);
		break;
	default:
		PrintUsage();
		break;
}

// ── 路徑 ────────────────────────────────────────────────────

// TswgLib 目錄就是本腳本所在目錄；不論從哪個目錄執行，根目錄都以腳本位置為準。
// 這裡刻意不用 CsSh 的 CsxDir()：它靠命令列裡結尾是 .csx 的參數認腳本位置，
// 而 file-based app 執行時命令列只有使用者參數（第 0 項是快取目錄裡的 exe），
// CsxDir() 會退回當前目錄，從別的目錄執行就會把當前目錄誤當成 TswgLib。
// 改用 CallerFilePath：編譯期就把本檔案的絕對路徑寫進預設參數，執行期直接得到腳本位置。
static Pth ScriptDir([CallerFilePath] string SourcePath = ""){
	var Dir = Path.GetDirectoryName(SourcePath);
	if(string.IsNullOrEmpty(Dir)){
		// 極端情況（來源路徑被編譯器抹掉）退回當前目錄，與 CsxDir() 的舊行為一致，
		// 寧可照舊失敗也不要亂猜一個根目錄。
		return Pwd();
	}
	return (Pth)Dir.Replace('\\', '/');
}

// ── 併行 ────────────────────────────────────────────────────

// 併行上限：CPU 數，但夾在 2..8。TswgLib 只有二十幾個倉庫，
// 開到 CPU 數以上不會更快，反而讓 git archive／tar 互相搶磁碟與網路。
static int BoundedDegree(){
	return Math.Clamp(Environment.ProcessorCount, 2, 8);
}

// 有界併行 map：結果按輸入順序放回，呼叫方可以照原順序輸出。
// 只提供這一套併行 helper，不在別處另開 SemaphoreSlim 或無上限 Task.Run。
static async Task<TOut[]> MapBounded<TIn, TOut>(
	IEnumerable<TIn> Items,
	Func<TIn, CT, Task<TOut>> Body,
	CT Ct
){
	var Source = Items.ToArray();
	var Results = new TOut[Source.Length];
	var Options = new ParallelOptions{
		MaxDegreeOfParallelism = BoundedDegree(),
		CancellationToken = Ct,
	};
	await Parallel.ForEachAsync(
		Enumerable.Range(0, Source.Length),
		Options,
		async (Index, Token) => {
			Results[Index] = await Body(Source[Index], Token);
		}
	);
	return Results;
}

// ── 命令實現 ────────────────────────────────────────────────

// 逐個庫倉檢查，報告分成「分支 / 未提交改動 / 落後 / 讀取失敗 / 非倉庫」五節。
// 閘門只看三件事：有未提交改動、沒有上游分支、領先上游；
// 只落後或只在非 master 分支不算不合格，因為那不影響這次提交能不能被別人取到。
// --report-only 只印報告、不設退出碼，等於原本 Sync.csx 的用法。
static async Task DoCheck(IList<string> A, CT Ct){
	var Opts = ParseOpts(A);
	var Only = Opts.TryGetValue("lib", out var L) ? L : null;
	var ReportOnly = Opts.ContainsKey("report-only");
	var Dirs = CheckDirs(Only);

	// 每個倉庫各自開 Repository，狀態掃描是同步 IO，交給有界 helper；
	// ReadRepo 自己吞掉單一倉庫的例外，個別損壞不會中斷整輪檢查。
	var Infos = await MapBounded(
		Dirs,
		(D, Token) => Task.FromResult(ReadRepo(D.Dir, false)),
		Ct
	);
	PrintCheckReport(ScriptDir(), Infos, ReportOnly);
}

// 寫一份只有 TswgLib 的版本清單。
// 不給 --out 時把 JSON 當唯一輸出丟到 stdout：清單常被管線接走（jq、重定向），
// 也避免在 TswgLib 倉庫裡留下一個未追蹤檔。狀態訊息一律走 stderr，才不會污染 stdout。
static async Task DoVerInfo(IList<string> A, CT Ct){
	var Opts = ParseOpts(A);
	var GeneratedAt = MkIsoTime(DateTimeOffset.Now);
	var Libs = await CollectLibs(Ct);
	var Json = BuildManifestJson(Libs, GeneratedAt);
	if(Opts.TryGetValue("out", out var Out)){
		await WriteTextFile((Pth)Out, Json, Ct);
		Console.Error.WriteLine($"已寫出 {Out}（{Libs.Count} 個庫）");
	}else{
		Console.Out.WriteLine(Json);
	}
}

// 輸出 TswgLib 的源碼文件夾，不壓縮。
// 解開後的佈局是 <out>/TswgLib/<庫目錄>/...，可直接把 <out>/TswgLib 當 TswgLib 用。
static async Task DoArchive(IList<string> A, CT Ct){
	var Opts = ParseOpts(A);
	if(!Opts.TryGetValue("out", out var Out)){
		throw new ArgumentException("archive 需要 --out <目錄>");
	}
	var GeneratedAt = MkIsoTime(DateTimeOffset.Now);
	var Libs = await CollectLibs(Ct);
	var Root = (Pth)Out;
	await Mkdir(Root, Ct);
	// 先建好共同的 TswgLib 父目錄，避免多個 ExportRepo 同時 Mkdir 同一個父層。
	await Mkdir(Root/"TswgLib", Ct);
	var Items = LibDirs()
		.OrderBy(X => X.Name, StringComparer.Ordinal)
		.Select(X => (Name: X.Name, Repo: X.Dir, Dest: Root/"TswgLib"/X.Name))
		.ToArray();
	await ExportReposBounded(Items, Ct);
	await WriteManifest(Root/"manifest.json", Libs, Ct, GeneratedAt);
	Echo($"已輸出 TswgLib 源碼到 {Root}/TswgLib（{Libs.Count} 個庫）");
}

// 產品倉 + TswgLib 合成一份 tar.gz，並在旁寫一份完整版本清單。
// 產品倉的目錄名用產品倉根目錄的名字；解開後 <產品名>/ 與 TswgLib/ 同級。
static async Task DoBundle(IList<string> A, CT Ct){
	var Opts = ParseOpts(A);
	if(!Opts.TryGetValue("product", out var ProductRaw)){
		throw new ArgumentException("bundle 需要 --product <產品倉根目錄>");
	}
	if(!Opts.TryGetValue("out", out var OutRaw)){
		throw new ArgumentException("bundle 需要 --out <目錄>");
	}
	var Product = FullPath((Pth)ProductRaw);
	var ProductName = BaseName(Product).ToString();
	var SkipCheck = Opts.ContainsKey("skip-check");
	// 產品自己的版本清單（可選）。給了就原封不動複製到包根，檔名就是 `manifest.json`；
	// 本腳本自己那份在 `TswgLib/manifest.json`，兩份分開放，不合併。
	var ProductManifest = Opts.TryGetValue("product-manifest", out var PmRaw) ? PmRaw : "";

	if(!IsDir(Product)){
		throw new DirectoryNotFoundException($"產品倉目錄不存在：{Product}");
	}
	// 產品路徑可能只是產品倉裡的一個子目錄（本模板就是這種佈局），
	// 所以允許 LibGit2Sharp 向上尋找倉庫，這與原本 `git -C <子目錄>` 的向上尋找行為一致。
	var ProductRepo = ReadRepo(Product, true);
	if(!ProductRepo.IsRepo){
		throw new InvalidOperationException($"產品倉不是 git 倉庫：{Product}");
	}
	if(ProductRepo.Error != null){
		throw new InvalidOperationException($"產品倉讀取失敗：{ProductRepo.Error}");
	}
	if(!SkipCheck){
		AssertRepoUsable(ProductName, ProductRepo);
		var LibDirsSorted = LibDirs()
			.OrderBy(X => X.Name, StringComparer.Ordinal)
			.ToArray();
		await AssertLibsUsable(LibDirsSorted, Ct);
	}

	var GeneratedAt = MkIsoTime(DateTimeOffset.Now);
	var Libs = await CollectLibs(Ct);
	var Out = (Pth)OutRaw;
	await Mkdir(Out, Ct);

	// 先在 out 下建暫存目錄，全部導出後再打包，最後刪掉暫存。
	var Stamp = DateTime.Now.ToString("yyyyMMddHHmmssfff");
	var Stage = Out/("_stage-"+Stamp);
	await Mkdir(Stage, Ct);
	try{
		await Mkdir(Stage/"TswgLib", Ct);
		var Exports = new List<(string Name, Pth Repo, Pth Dest)>{
			(ProductName, Product, Stage/ProductName),
		};
		Exports.AddRange(LibDirs()
			.OrderBy(X => X.Name, StringComparer.Ordinal)
			.Select(X => (Name: X.Name, Repo: X.Dir, Dest: Stage/"TswgLib"/X.Name)));
		await ExportReposBounded(Exports, Ct);
		// 清單只放 `TswgLib/` 底下：它所描述的就是那一堆庫，放在那裡最自然；
		// 包根不再放一份，也不另外輸出到包外。
		var ManifestPath = Stage/"TswgLib"/"manifest.json";
		await WriteManifest(ManifestPath, Libs, Ct, GeneratedAt, ProductName, ProductRepo);

		// 產品自己的版本清單原封不動放進包根，檔名就是 `manifest.json`：
		// 包根的這個名字是留給產品的，本腳本自己那份已經移到 `TswgLib/` 底下。
		if(ProductManifest != ""){
			if(!IsFile((Pth)ProductManifest)){
				throw new FileNotFoundException($"找不到產品版本清單：{ProductManifest}", ProductManifest);
			}
			await Cp((Pth)ProductManifest, Stage/"manifest.json", Ct);
		}

		// 檔名不帶版本號：語義版本是產品自己的事，這份源碼包的識別靠提交。
		var BaseNameNoExt = $"{ProductName}-src";
		var TarPath = Out/(BaseNameNoExt+".tar.gz");
		// -czf 直接產生 gzip；內容只有上面三個目錄與 manifest，沒有任何 .git。
		var R = await TryCmd("tar", ["-czf", (string)TarPath, "-C", (string)Stage, "."]).Out(Ct);
		if(!R.IsSuccess){
			throw new InvalidOperationException($"tar 失敗，退出碼 {R.ExitCode}");
		}
		Echo($"已輸出 {TarPath}");
		Echo($"清單在包內的 TswgLib/manifest.json");
	}finally{
		await Rm(Stage, Ct);
	}
}

// ── submod ─────────────────────────────────────────────────

static async Task DoSubmod(IList<string> A, CT Ct){
	if(A.Count == 0){
		PrintSubmodUsage();
		return;
	}
	var Action = A[0];
	var Rest = A.Skip(1).ToList();
	switch(Action){
		case "pull":
			await DoSubmodPull(Rest, Ct);
			break;
		case "sync":
			await DoSubmodSync(Rest, Ct);
			break;
		case "add":
			await DoSubmodAdd(Rest, Ct);
			break;
		default:
			PrintSubmodUsage();
			throw new ArgumentException($"submod 不認識的動作：{Action}");
	}
}

static void PrintSubmodUsage(){
	Console.Error.WriteLine("用法：");
	Console.Error.WriteLine("  dotnet TswgLib.cs submod pull [--dry-run] [--stage]");
	Console.Error.WriteLine("  dotnet TswgLib.cs submod add <目錄> [--dry-run] [--no-stage] [--allow-unpushed]");
	Console.Error.WriteLine("  dotnet TswgLib.cs submod sync -f");
}

// submod 自己的旗標解析；位置參數只在 add 的專用解析器處理，不污染 ParseOpts。
static Dictionary<string, string> ParseSubmodFlags(IList<string> A, string Context, params string[] Allowed){
	var Opts = ParseOpts(A);
	foreach(var Key in Opts.Keys){
		if(!Allowed.Contains(Key, StringComparer.Ordinal)){
			throw new ArgumentException($"{Context} 不認識的參數：--{Key}");
		}
	}
	return Opts;
}

static async Task DoSubmodPull(IList<string> A, CT Ct){
	var Opts = ParseSubmodFlags(A, "submod pull", "dry-run", "stage");
	var DryRun = Opts.ContainsKey("dry-run");
	var Stage = Opts.ContainsKey("stage");
	var Root = ScriptDir();
	var Entries = await ReadGitmodulesEntries(Root, Ct);
	var Plans = await PlanSubmodPull(Root, Entries, Ct);

	if(DryRun){
		PrintSubmodPullPlans(Root, Plans, true, Stage);
		var Blocked = Plans.Count(P => P.Failure != null);
		var Dirty = Plans.Count(P => P.Pull && P.Dirty && P.Failure == null);
		Echo($"submod pull dry-run：待註冊 {Plans.Count(P => P.Register && P.Failure == null)}、"
			+ $"待初始化 {Plans.Count(P => P.Init && P.Failure == null)}、"
			+ $"待 pull {Plans.Count(P => P.Pull && !P.Dirty && P.Failure == null)}、"
			+ $"將跳過 {Dirty}（有未提交改動）、失敗 {Blocked}；沒有寫入任何檔案。");
		if(Blocked > 0){
			Environment.ExitCode = 1;
		}
		return;
	}

	await ExecuteSubmodPull(Root, Plans, Stage, Ct);
}

// 建立每個倉庫的計畫。這裡只讀狀態，不執行任何寫操作；真正的 git 寫入在 ExecuteSubmodPull。
// 讀狀態用有界 helper 併行，單一倉庫的例外只記在它自己的計畫裡。
static async Task<List<SubmodPullPlan>> PlanSubmodPull(
	Pth Root, Dictionary<string, GitmodulesEntry> Entries, CT Ct
){
	var DirItems = LsDir(Root)
		.Select(D => (Name: BaseName(D).ToString(), Dir: D))
		.Where(X => !X.Name.StartsWith('.') && IsDir(X.Dir))
		.OrderBy(X => X.Name, StringComparer.Ordinal)
		.ToArray();
	var Seen = DirItems
		.Select(X => X.Name)
		.ToHashSet(StringComparer.Ordinal);

	var Plans = (await MapBounded(
		DirItems,
		(D, Token) => Task.FromResult(PlanOneDir(D.Name, D.Dir, Entries)),
		Ct
	)).ToList();

	// 目錄整個不存在的情況不會出現在 LsDir；從 .gitmodules 反過來找。
	foreach(var Entry in Entries.Values.OrderBy(X => X.Name, StringComparer.Ordinal)){
		if(Seen.Contains(Entry.Name)){
			continue;
		}
		var Dir = Root/Entry.Path;
		var Plan = new SubmodPullPlan{Name = Entry.Name, Path = Entry.Path, Dir = Dir, Branch = Entry.Branch};
		Plans.Add(Plan);
		if(!IsDir(Dir) || IsEmptyDir(Dir)){
			Plan.Init = true;
		}else if(IsRepoRoot(Dir)){
			// 第一層掃描沒看到它，代表 .gitmodules 的 path 指到巢狀目錄；本輪不處理。
			Plan.Failure = "子模組路徑不在 TswgLib 第一層，未處理";
		}else{
			Plan.Failure = "目錄存在但不是 git 倉庫";
		}
	}

	return Plans.OrderBy(X => X.Name, StringComparer.Ordinal).ToList();
}

// 讀單一目錄的狀態，產生它的計畫；不 Echo，讓併行輸出不會交錯。
static SubmodPullPlan PlanOneDir(string Name, Pth D, Dictionary<string, GitmodulesEntry> Entries){
	Entries.TryGetValue(Name, out var Entry);
	var Plan = new SubmodPullPlan{
		Name = Name,
		Path = Name,
		Dir = D,
		Branch = Entry?.Branch ?? "",
	};
	try{
		if(IsRepoRoot(D)){
			var Info = ReadRepo(D, false);
			Plan.Url = Info.GitUrl;
			Plan.IsDetached = Info.IsDetached;
			Plan.Dirty = Info.HasUncommittedChanges;
			// detached 沒有當前分支，只能退回 .gitmodules 的 branch，再退回 master。
			Plan.Branch = Info.Branch != "" ? Info.Branch : (Entry?.Branch ?? "master");
			Plan.Register = Entry == null;
			Plan.Pull = true;
			if(Info.Error != null){
				Plan.Failure = $"讀取失敗：{Info.Error}";
			}else if(Plan.Url == ""){
				Plan.Failure = "沒有 origin remote";
			}
			// 有未提交改動只擋 pull，不擋註冊；.gitmodules 仍要能補齊。
			return Plan;
		}

		if(Entry == null){
			Plan.Failure = IsEmptyDir(D)
				? "空目錄且 .gitmodules 沒有條目，無法補註冊"
				: "不是 git 倉庫";
			return Plan;
		}
		if(IsEmptyDir(D)){
			Plan.Init = true;
		}else{
			Plan.Failure = "目錄存在但不是 git 倉庫";
		}
	}catch(Exception Ex){
		Plan.Failure = $"讀取失敗：{Ex.Message}";
	}
	return Plan;
}

// 讀 .gitmodules 的所有條目；檔案不存在就是空表，不會為了讀取而建立它。
static async Task<Dictionary<string, GitmodulesEntry>> ReadGitmodulesEntries(Pth Root, CT Ct){
	var Ans = new Dictionary<string, GitmodulesEntry>(StringComparer.Ordinal);
	if(!IsFile(Root/".gitmodules")){
		return Ans;
	}
	var R = await RunGit(Root, ["config", "-f", ".gitmodules", "--get-regexp", @"^submodule\..*\.path$"], Ct);
	if(R.Code != 0){
		// 檔案存在但沒有條目時 git config 也回 1；只有 stderr 有內容才當真錯誤。
		if(R.Stderr.Trim() != ""){
			throw new InvalidOperationException($"讀取 .gitmodules 失敗：{TailOf(R.Stderr)}");
		}
		return Ans;
	}
	foreach(var Line in R.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)){
		var M = Regex.Match(Line.TrimEnd(), @"^submodule\.(.+)\.path\s+(.+)$");
		if(!M.Success){
			continue;
		}
		var Name = M.Groups[1].Value;
		var Url = await ReadGitmodulesValue(Root, $"submodule.{Name}.url", Ct) ?? "";
		var Branch = await ReadGitmodulesValue(Root, $"submodule.{Name}.branch", Ct) ?? "";
		Ans[Name] = new GitmodulesEntry{
			Name = Name,
			Path = M.Groups[2].Value,
			Url = Url,
			Branch = Branch,
		};
	}
	return Ans;
}

static async Task<string?> ReadGitmodulesValue(Pth Root, string Key, CT Ct){
	var R = await RunGit(Root, ["config", "-f", ".gitmodules", "--get", Key], Ct);
	if(R.Code == 0){
		return R.Stdout.Trim();
	}
	// 沒有這個鍵時 git config 回 1 且 stderr 為空；有 stderr 才當成檔案或格式錯誤。
	if(R.Stderr.Trim() != ""){
		throw new InvalidOperationException($"讀取 .gitmodules 的 {Key} 失敗：{TailOf(R.Stderr)}");
	}
	return null;
}

// add 只看同名 section 的 path 是否存在；有 section 但沒有 path 視為沒有條目。
static async Task<GitmodulesEntry?> ReadGitmodulesEntry(Pth Root, string Name, CT Ct){
	if(!IsFile(Root/".gitmodules")){
		return null;
	}
	var PathValue = await ReadGitmodulesValue(Root, $"submodule.{Name}.path", Ct);
	if(PathValue == null){
		return null;
	}
	var Url = await ReadGitmodulesValue(Root, $"submodule.{Name}.url", Ct) ?? "";
	var Branch = await ReadGitmodulesValue(Root, $"submodule.{Name}.branch", Ct) ?? "";
	return new GitmodulesEntry{Name = Name, Path = PathValue, Url = Url, Branch = Branch};
}

static void PrintSubmodPullPlans(Pth Root, List<SubmodPullPlan> Plans, bool DryRun, bool Stage){
	foreach(var P in Plans){
		if(P.Failure != null){
			Echo($"[失敗] {P.Name}：{P.Failure}");
			continue;
		}
		if(P.Register){
			Echo($"[待註冊] {P.Name}  url={P.Url}  branch={P.Branch}");
		}
		if(P.Init){
			Echo($"[待初始化] {P.Name}");
		}
		if(P.Pull){
			Echo(P.IsDetached
				? $"[待 pull] {P.Name}  detached，先 checkout {P.Branch}" + (P.Dirty ? "（有未提交改動，將跳過）" : "")
				: $"[待 pull] {P.Name}  分支 {P.Branch}" + (P.Dirty ? "（有未提交改動，將跳過）" : ""));
		}
	}

	if(!DryRun){
		return;
	}
	Echo("");
	foreach(var P in Plans.Where(X => X.Failure == null && X.Register)){
		PrintGitCmd(Root, ["config", "-f", ".gitmodules", $"submodule.{P.Name}.path", P.Path]);
		PrintGitCmd(Root, ["config", "-f", ".gitmodules", $"submodule.{P.Name}.url", P.Url]);
		PrintGitCmd(Root, ["config", "-f", ".gitmodules", $"submodule.{P.Name}.branch", P.Branch]);
	}
	if(Plans.Any(X => X.Failure == null && (X.Register || X.Init || X.Pull))){
		PrintGitCmd(Root, ["submodule", "init"]);
	}
	foreach(var P in Plans.Where(X => X.Failure == null && X.Init)){
		PrintGitCmd(Root, ["submodule", "update", "--init", "--", P.Path]);
	}
	foreach(var P in Plans.Where(X => X.Failure == null && X.Pull && !X.Dirty)){
		if(P.IsDetached){
			PrintGitCmd(P.Dir, ["checkout", P.Branch]);
		}
		PrintGitCmd(P.Dir, ["pull", "--ff-only", "origin", P.Branch]);
	}
	if(Stage){
		foreach(var P in Plans.Where(X => X.Failure == null && X.Pull && !X.Dirty)){
			Echo($"  # --stage：pull 後若 HEAD 有變，再 git -C {Q((string)Root)} add {Q(P.Name)}");
		}
	}
}

// 實際執行 pull 計畫。註冊／init／update／stage 序列，pull 有界併行；
// 併行階段不 Echo，全部跑完後按目錄名排序統一印結果。
static async Task ExecuteSubmodPull(Pth Root, List<SubmodPullPlan> Plans, bool Stage, CT Ct){
	var Staged = 0;
	var GlobalFailed = false;

	// 先補 .gitmodules；會寫同一個檔案，必須序列。
	foreach(var P in Plans.Where(X => X.Register && X.Failure == null)){
		var Ok = await RunGitStep(Root, ["config", "-f", ".gitmodules", $"submodule.{P.Name}.path", P.Path], Ct)
			&& await RunGitStep(Root, ["config", "-f", ".gitmodules", $"submodule.{P.Name}.url", P.Url], Ct)
			&& await RunGitStep(Root, ["config", "-f", ".gitmodules", $"submodule.{P.Name}.branch", P.Branch], Ct);
		if(!Ok){
			P.Failure = "寫入 .gitmodules 失敗";
			P.Result = "失敗";
			P.Detail = P.Failure;
		}
	}

	// 只寫本地 .git/config，序列執行。
	if(Plans.Any(X => X.Failure == null)){
		if(!await RunGitStep(Root, ["submodule", "init"], Ct)){
			GlobalFailed = true;
			Echo("[失敗] git submodule init 失敗，後續仍逐庫嘗試。");
		}
	}

	// 會動工作區與索引，且數量通常很少，序列執行。
	foreach(var P in Plans.Where(X => X.Init && X.Failure == null)){
		if(await RunGitStep(Root, ["submodule", "update", "--init", "--", P.Path], Ct)){
			P.Result = "成功";
			P.Detail = "初始化完成";
		}else{
			P.Failure = "初始化失敗";
			P.Result = "失敗";
			P.Detail = P.Failure;
		}
	}

	// pull 是可併行的外部進程；每個倉庫的結果只寫自己的 Plan，不 Echo。
	var PullPlans = Plans
		.Where(X => X.Pull && X.Failure == null)
		.OrderBy(X => X.Name, StringComparer.Ordinal)
		.ToArray();
	await MapBounded(
		PullPlans,
		async (P, Token) => {
			await PullOne(P, Token);
			return true;
		},
		Ct
	);

	var Success = Plans.Count(X => X.Result == "成功");
	var Skipped = Plans.Count(X => X.Result == "跳過");
	var Failed = Plans.Count(X => X.Result == "失敗" || X.Failure != null);
	var Changed = Plans.Count(X => X.HeadChanged);

	PrintSubmodPullResults(Plans);
	Echo($"有 {Changed} 個子倉庫指標變了。");

	if(Stage){
		// 會寫 TswgLib 的索引，序列執行。
		foreach(var P in Plans.Where(X => X.HeadChanged && X.Result == "成功")){
			if(await RunGitStep(Root, ["add", P.Path], Ct)){
				Staged++;
			}else{
				GlobalFailed = true;
				Echo($"[失敗] stage {P.Name} 失敗");
			}
		}
		Echo($"已 stage {Staged} 個。");
	}

	Echo($"submod pull 完成：成功 {Success}、跳過 {Skipped}、失敗 {Failed}。");
	if(Failed > 0 || GlobalFailed){
		Environment.ExitCode = 1;
	}
}

// 單一倉庫的 pull；只讀寫自己的 Plan，不 Echo，讓併行輸出不會交錯。
static async Task PullOne(SubmodPullPlan P, CT Ct){
	try{
		if(P.Dirty){
			P.Failure = "有未提交改動，跳過（不 stash、不 reset）";
			P.Result = "失敗";
			P.Detail = P.Failure;
			return;
		}

		var Before = await GitHead(P.Dir, Ct);
		if(P.IsDetached){
			var Checkout = await RunGit(P.Dir, ["checkout", P.Branch], Ct);
			if(Checkout.Code != 0){
				P.Failure = "checkout 失敗";
				P.Result = "失敗";
				P.Detail = P.Failure;
				P.StderrTail = TailOf(Checkout.Stderr);
				return;
			}
		}

		var Pull = await RunGit(P.Dir, ["pull", "--ff-only", "origin", P.Branch], Ct);
		if(Pull.Code != 0){
			P.Failure = "pull 失敗（非 fast-forward 或遠端問題）";
			P.Result = "失敗";
			P.Detail = P.Failure;
			P.StderrTail = TailOf(Pull.Stderr);
			return;
		}

		var After = await GitHead(P.Dir, Ct);
		if(Before == "" || After == ""){
			P.Result = "成功";
			P.Detail = "pull 成功（HEAD 無法比對，未判斷是否變更）";
			return;
		}
		P.HeadChanged = Before != After;
		P.Result = P.HeadChanged ? "成功" : "跳過";
		P.Detail = P.HeadChanged
			? $"HEAD {ShortSha(Before)} → {ShortSha(After)}"
			: "已是最新";
	}catch(Exception Ex){
		P.Failure = Ex.Message;
		P.Result = "失敗";
		P.Detail = Ex.Message;
	}
}

// 全部執行完後才印；按目錄名排序，避免併行輸出交錯。
static void PrintSubmodPullResults(List<SubmodPullPlan> Plans){
	foreach(var P in Plans.OrderBy(X => X.Name, StringComparer.Ordinal)){
		var Status = P.Result ?? (P.Failure != null ? "失敗" : null);
		if(Status == null){
			continue;
		}
		var Detail = P.Detail ?? P.Failure;
		Echo($"[{Status}] {P.Name}" + (string.IsNullOrWhiteSpace(Detail) ? "" : $"：{Detail}"));
		if(!string.IsNullOrWhiteSpace(P.StderrTail)){
			Echo("  ! " + P.StderrTail);
		}
	}
}

// ── submod sync ─────────────────────────────────────────────

// 把每個在 .gitmodules 有條目、且是 TswgLib 第一層倉庫根的子倉強制對齊 origin/<branch>。
// 這是破壞性操作：只有明確帶 -f 才會往下走；缺少 -f 或參數不合法時，
// 在讀取、改動任何倉庫之前就以退出碼 2 結束。
static async Task DoSubmodSync(IList<string> A, CT Ct){
	if(!TryParseSubmodSyncFlags(A, out var Force, out var ArgError)){
		Console.Error.WriteLine($"錯誤：{ArgError}");
		PrintSubmodUsage();
		Environment.ExitCode = 2;
		return;
	}
	if(!Force){
		Console.Error.WriteLine("submod sync 會丟掉子倉的本地改動、未跟蹤檔案與本地未推送提交；必須加 -f 才會執行。");
		Environment.ExitCode = 2;
		return;
	}

	// 只從 .gitmodules 找目標；不掃描其他目錄，也不碰 TswgLib 自己。
	var Root = ScriptDir();
	var Entries = await ReadGitmodulesEntries(Root, Ct);
	var Tasks = CollectSubmodSyncTasks(Root, Entries);
	if(Tasks.Count == 0){
		Echo("submod sync：沒有可同步的子倉（只處理 TswgLib 第一層、已存在且為倉庫根的目錄）。");
		return;
	}

	// 各倉庫互不相干，交給有界 helper 併行；worker 只寫自己的 Task，不 Echo。
	await MapBounded(
		Tasks,
		async (T, Token) => {
			await SyncOneSubmod(T, Token);
			return true;
		},
		Ct
	);

	// 全部跑完才統一輸出，避免多個 git 進程的訊息交錯。
	PrintSubmodSyncResults(Tasks);
	var Failed = Tasks.Count(X => X.Failure != null);
	var Changed = Tasks.Count(X => X.Failure == null && X.Changed);
	Echo($"submod sync 完成：成功 {Tasks.Count - Failed}、有變更 {Changed}、失敗 {Failed}。");
	if(Failed > 0){
		Environment.ExitCode = 1;
	}
}

// sync 只認 -f。這裡刻意不用 ParseOpts：後者只認 --名，短旗標 -f 會被當成未知參數。
static bool TryParseSubmodSyncFlags(IList<string> A, out bool Force, out string? Error){
	Force = false;
	Error = null;
	foreach(var S in A){
		if(S == "-f"){
			Force = true;
			continue;
		}
		Error = $"submod sync 不認識的參數：{S}（只接受 -f）";
		return false;
	}
	return true;
}

// 從 .gitmodules 條目挑出可同步的目標。
// 只收第一層、目錄存在且自己是倉庫根的路徑；巢狀路徑、缺失目錄與非倉庫一律跳過，
// 因為 sync 不負責補註冊、初始化或修復。
static List<SubmodSyncTask> CollectSubmodSyncTasks(Pth Root, Dictionary<string, GitmodulesEntry> Entries){
	var Ans = new List<SubmodSyncTask>();
	var Seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
	foreach(var Entry in Entries.Values.OrderBy(X => X.Name, StringComparer.Ordinal)){
		var Dir = Root/Entry.Path;
		// 只處理 TswgLib 的第一層目錄；path 指到巢狀目錄時不在本命令範圍。
		if(!string.Equals((string)FullPath(DirName(Dir)), (string)FullPath(Root), StringComparison.OrdinalIgnoreCase)){
			continue;
		}
		if(!IsDir(Dir) || !IsRepoRoot(Dir)){
			continue;
		}
		// 多個 section 指到同一個目錄時只做一次，避免兩個 worker 同時改同一個倉庫。
		if(!Seen.Add((string)FullPath(Dir))){
			continue;
		}
		Ans.Add(new SubmodSyncTask{
			Name = BaseName(Dir).ToString(),
			Dir = Dir,
			Branch = Entry.Branch,
		});
	}
	return Ans;
}

// 單一子倉的同步流程；只讀寫自己的 Task，不 Echo，失敗也留在 Task 裡不往外拋。
// 順序固定為 fetch → 決定分支 → 必要時 checkout → reset --hard → clean -fd；
// 目的是讓工作區與遠端一個字都不差，所以未跟蹤檔案也一併清掉。
static async Task SyncOneSubmod(SubmodSyncTask T, CT Ct){
	try{
		// 1. 先抓遠端。fetch 失敗就沒有可信的 origin/<branch> 可對齊。
		var Fetch = await RunGit(T.Dir, ["fetch", "origin"], Ct);
		if(Fetch.Code != 0){
			T.Failure = SubmodSyncGitFailure("fetch origin", Fetch.Stderr, Fetch.Code);
			return;
		}

		// 2. 目標分支：.gitmodules 優先；否則沿用當前分支；detached 且沒設定就算失敗。
		var Current = await RunGit(T.Dir, ["symbolic-ref", "--quiet", "--short", "HEAD"], Ct);
		var CurrentBranch = Current.Code == 0 ? Current.Stdout.Trim() : "";
		var Target = T.Branch;
		if(Target == ""){
			if(CurrentBranch == ""){
				T.Failure = "無法決定目標分支：.gitmodules 沒有 branch，且 HEAD 為 detached";
				return;
			}
			Target = CurrentBranch;
		}
		T.Branch = Target;

		// 3. 先記同步前的 HEAD；detached 或不在目標分支時先切過去。
		T.BeforeSha = await GitHead(T.Dir, Ct);
		if(CurrentBranch != Target){
			// 本地已有同名分支就只切換；沒有才用 -B 從 origin/<branch> 建出來。
			// 切換一律帶 -f：本命令的語義就是丟掉本地改動，而帶著未提交改動切分支
			// git 本身會拒絕（目標分支上同一個檔案有不同的已跟蹤版本），
			// 不帶 -f 就會在本該最需要它的情況（在別的分支上又髒）失敗。
			var Local = await RunGit(T.Dir, ["show-ref", "--verify", "--quiet", $"refs/heads/{Target}"], Ct);
			var Checkout = Local.Code == 0
				? await RunGit(T.Dir, ["checkout", "-f", Target], Ct)
				: await RunGit(T.Dir, ["checkout", "-f", "-B", Target, $"origin/{Target}"], Ct);
			if(Checkout.Code != 0){
				T.Failure = SubmodSyncGitFailure($"checkout {Target}", Checkout.Stderr, Checkout.Code);
				return;
			}
		}

		// 4. 提交與已跟蹤的工作區檔案都對齊遠端。
		var Reset = await RunGit(T.Dir, ["reset", "--hard", $"origin/{Target}"], Ct);
		if(Reset.Code != 0){
			T.Failure = SubmodSyncGitFailure($"reset --hard origin/{Target}", Reset.Stderr, Reset.Code);
			return;
		}

		// 5. 清掉未跟蹤檔案與未跟蹤目錄，工作區才算與遠端一致。
		// 不加 -x：被 .gitignore 的建置產物（bin、obj）不算「與遠端不一致」，留著不影響建置。
		// 不加第二個 -f：git clean 默認不刪由另一個 git 倉庫管理的目錄，
		// 子倉裡獨立檢出的嵌套倉庫因此不會被連根刪掉。
		var Clean = await RunGit(T.Dir, ["clean", "-fd"], Ct);
		if(Clean.Code != 0){
			T.Failure = SubmodSyncGitFailure("clean -fd", Clean.Stderr, Clean.Code);
			return;
		}

		// 6. 記錄同步後的 HEAD；讀不到就當失敗，免得印出空 sha 讓人誤會。
		T.AfterSha = await GitHead(T.Dir, Ct);
		if(T.AfterSha == ""){
			T.Failure = "reset 後無法讀取 HEAD";
			return;
		}
		T.Changed = T.BeforeSha != T.AfterSha;
	}catch(Exception Ex){
		T.Failure = Ex.Message;
	}
}

// 把 git 的 stderr 尾段併進失敗原因；只有退出碼、沒有訊息時也要看得懂。
static string SubmodSyncGitFailure(string Action, string Stderr, int Code){
	var Tail = TailOf(Stderr);
	return Tail == ""
		? $"{Action} 失敗（退出碼 {Code}）"
		: $"{Action} 失敗：{Tail}";
}

// 全部跑完後才印；按目錄名排序，避免併行輸出交錯。
static void PrintSubmodSyncResults(IList<SubmodSyncTask> Tasks){
	foreach(var T in Tasks.OrderBy(X => X.Name, StringComparer.Ordinal)){
		if(T.Failure != null){
			Echo($"[失敗] {T.Name}：{T.Failure}");
			continue;
		}
		var Before = T.BeforeSha == "" ? "-" : ShortSha(T.BeforeSha);
		var After = ShortSha(T.AfterSha);
		Echo(T.Changed
			? $"[同步] {T.Name} {Before} → {After}"
			: $"[同步] {T.Name} {Before} → {After}（已是遠端最新）");
	}
}

static string ShortSha(string Sha){
	return Sha.Length > 7 ? Sha[..7] : Sha;
}

static (string Dir, Dictionary<string, string> Opts) ParseSubmodAddArgs(IList<string> A){
	var Opts = new Dictionary<string, string>(StringComparer.Ordinal);
	string? Dir = null;
	foreach(var S in A){
		if(S.StartsWith("--")){
			var Key = S.Substring(2);
			if(Key is not ("dry-run" or "no-stage" or "allow-unpushed")){
				throw new ArgumentException($"submod add 不認識的參數：{S}");
			}
			Opts[Key] = "";
			continue;
		}
		if(Dir != null){
			throw new ArgumentException($"submod add 只接受一個目錄：{S}");
		}
		Dir = S;
	}
	if(Dir == null){
		throw new ArgumentException("submod add 需要 <目錄>");
	}
	return (Dir, Opts);
}

static Pth ResolveSubmodDir(Pth Root, string Raw){
	var P = Path.IsPathRooted(Raw) ? (Pth)Raw : Root/(Pth)Raw;
	return FullPath(P);
}

static async Task DoSubmodAdd(IList<string> A, CT Ct){
	var (DirArg, Opts) = ParseSubmodAddArgs(A);
	var DryRun = Opts.ContainsKey("dry-run");
	var NoStage = Opts.ContainsKey("no-stage");
	var AllowUnpushed = Opts.ContainsKey("allow-unpushed");

	var Root = ScriptDir();
	var Dir = ResolveSubmodDir(Root, DirArg);
	var Name = BaseName(Dir).ToString();
	if(Name == ""){
		throw new ArgumentException($"無法從路徑取得目錄名：{Dir}");
	}
	if(!string.Equals((string)FullPath(DirName(Dir)), (string)FullPath(Root), StringComparison.OrdinalIgnoreCase)){
		throw new ArgumentException($"只能註冊 TswgLib 第一層的目錄：{Dir}");
	}
	if(!IsDir(Dir)){
		throw new DirectoryNotFoundException($"目錄不存在：{Dir}");
	}
	if(!IsRepoRoot(Dir)){
		throw new InvalidOperationException($"不是 git 倉庫：{Dir}");
	}

	var Info = ReadRepo(Dir, false);
	if(!Info.IsRepo || Info.Error != null){
		throw new InvalidOperationException($"讀取倉庫失敗：{Dir} {Info.Error}");
	}
	if(Info.IsDetached || Info.Branch == ""){
		throw new InvalidOperationException($"HEAD 處於 detached，沒有可寫入 .gitmodules 的分支：{Dir}");
	}
	if(Info.GitUrl == ""){
		throw new InvalidOperationException($"沒有 origin remote：{Dir}");
	}

	var Existing = await ReadGitmodulesEntry(Root, Name, Ct);
	if(Existing != null){
		if(NormalizeGitUrl(Existing.Url) == Info.GitUrl){
			Echo($"已註冊：submodule.{Name}（url 相同），不重複寫入。");
			return;
		}
		throw new InvalidOperationException(
			$"已存在 submodule.{Name}，但 url 不同：現有 {Existing.Url}，origin {Info.GitUrl}；不自動覆蓋。");
	}

	if(Info.Unpushed && !AllowUnpushed){
		throw new InvalidOperationException(
			$"{Name} 的 HEAD 未推到 origin/{Info.Branch}；如仍要註冊，加 --allow-unpushed。");
	}
	if(Info.Unpushed){
		Echo($"警告：{Name} 的 HEAD 未推到 origin/{Info.Branch}，依 --allow-unpushed 繼續。");
	}

	var Config = new List<(string Key, string Value)>{
		($"submodule.{Name}.path", Name),
		($"submodule.{Name}.url", Info.GitUrl),
		($"submodule.{Name}.branch", Info.Branch),
	};

	if(DryRun){
		Echo($"[將註冊] {Name}");
		foreach(var (Key, Value) in Config){
			PrintGitCmd(Root, ["config", "-f", ".gitmodules", Key, Value]);
		}
		PrintGitCmd(Root, ["submodule", "init"]);
		if(!NoStage){
			PrintGitCmd(Root, ["add", ".gitmodules", Name]);
		}
		Echo("dry-run：沒有寫入 .gitmodules，也沒有 stage。");
		return;
	}

	foreach(var (Key, Value) in Config){
		if(!await RunGitStep(Root, ["config", "-f", ".gitmodules", Key, Value], Ct)){
			throw new InvalidOperationException($"寫入 .gitmodules 失敗：{Key}");
		}
	}
	if(!await RunGitStep(Root, ["submodule", "init"], Ct)){
		throw new InvalidOperationException("git submodule init 失敗。");
	}
	if(!NoStage){
		if(!await RunGitStep(Root, ["add", ".gitmodules", Name], Ct)){
			throw new InvalidOperationException("git add 失敗。");
		}
	}
	Echo(NoStage
		? $"已寫入 .gitmodules（未 stage）。下一步：git add .gitmodules {Name} 後 commit。"
		: $"已寫入 .gitmodules 並 stage。下一步：git commit -m \"chore: add {Name} submodule\"。");
}

// ── git 命令輔助 ────────────────────────────────────────────

// 在指定目錄執行 git；不因非零退出碼拋錯，交給呼叫方決定。
static async Task<(string Stdout, string Stderr, int Code)> RunGit(Pth Dir, IList<string> Args, CT Ct){
	var L = new List<string>{"-C", (string)Dir};
	L.AddRange(Args);
	var R = await TryCmd("git", L).Text(Ct);
	return (R.Stdout, R.Stderr, R.Exit.ExitCode);
}

// 讀 HEAD；失敗回空串，讓呼叫方把「無法判斷是否變了」當成沒變。
static async Task<string> GitHead(Pth Dir, CT Ct){
	var R = await RunGit(Dir, ["rev-parse", "HEAD"], Ct);
	return R.Code == 0 ? R.Stdout.Trim() : "";
}

// 印出即將執行的 git 命令；實際執行與 dry-run 共用同一種格式。
static void PrintGitCmd(Pth Dir, IList<string> Args){
	var Parts = new List<string>{"git", "-C", Q((string)Dir)};
	Parts.AddRange(Args.Select(X => Q(X)));
	Echo("  $ " + string.Join(" ", Parts));
}

// 執行一步 git；失敗時把 stderr 尾段印出來，不要只丟退出碼。
static async Task<bool> RunGitStep(Pth Dir, IList<string> Args, CT Ct){
	PrintGitCmd(Dir, Args);
	var R = await RunGit(Dir, Args, Ct);
	if(R.Code == 0){
		return true;
	}
	var Stderr = TailOf(R.Stderr);
	Echo("  ! " + (Stderr == "" ? $"退出碼 {R.Code}" : Stderr));
	return false;
}

// 只取 stderr 最後幾行；git 的錯誤通常在最後。
static string TailOf(string Text){
	var Lines = Text.Trim().Split('\n', StringSplitOptions.RemoveEmptyEntries);
	return string.Join(" / ", Lines.TakeLast(6).Select(X => X.TrimEnd()));
}

// ── 倉庫資訊 ────────────────────────────────────────────────

// 讀取一個倉庫的來源與狀態。
// AllowDiscover 為 true 時允許往上找倉庫根（產品路徑可能只是倉庫裡的一個子目錄）；
// 為 false 時只認目錄自己帶 .git 的情況，避免把 TswgLib 的子目錄誤認成外層倉庫。
static RepoInfo ReadRepo(Pth Dir, bool AllowDiscover){
	var Info = new RepoInfo{
		Name = BaseName(Dir).ToString(),
		Dir = (string)Dir,
	};
	var OpenPath = (string)Dir;
	if(AllowDiscover){
		var Discovered = Repository.Discover(OpenPath);
		if(Discovered == null){
			return Info;
		}
		OpenPath = Discovered;
	}else if(!IsRepoRoot(Dir)){
		return Info;
	}

	// 能走到這裡就代表「這裡應該是個倉庫」；即使打開失敗也記成讀取失敗，
	// 而不是誤報成「不是 git 倉庫」。
	Info.IsRepo = true;
	try{
		using var Repo = new Repository(OpenPath);
		var Head = Repo.Head;
		var Tip = Head.Tip;

		Info.IsDetached = Repo.Info.IsHeadDetached;
		// 分離頭部沒有分支名，清單裡留空；分支名只在有實際分支時才有意義。
		Info.Branch = Info.IsDetached || Tip == null ? "" : Head.FriendlyName;
		Info.Commit = Tip?.Sha ?? "";
		// 提交時刻：清單裡除了「哪一份」，還要能看出「什麼時候的」。
		// 用 committer 時間：rebase／cherry-pick 之後 author 時間可能還是原作者的舊時間。
		Info.CommittedAt = Tip == null ? "" : MkIsoTime(Tip.Committer.When);
		var Origin = Repo.Network.Remotes.FirstOrDefault(X => X.Name == "origin");
		Info.GitUrl = NormalizeGitUrl(Origin?.Url ?? "");
		Info.Tag = FindHeadTag(Repo);

		// 未提交改動的判定沿用 Sync.csx：索引裡的 gitlink 與工作區中的嵌套倉庫
		// 都是別人的倉庫，父庫不為它們的狀態負責。
		var WorkDir = Repo.Info.WorkingDirectory;
		if(WorkDir != null){
			Info.ChangedFileCount = CountChangedFiles(Repo, WorkDir);
			Info.HasUncommittedChanges = Info.ChangedFileCount > 0;
		}

		// 清單的 Dirty 判定順序：先看遠端有沒有同名分支，再看 HEAD 是否已包含在
		// 遠端分支裡，最後才看工作區。三條都只讀本地已有的遠端追蹤引用，不連網。
		Info.Unpushed = !IsHeadPushed(Repo, Info.Branch, Tip);
		Info.Dirty = ComputeManifestDirty(Repo, Info, Origin, Tip);

		// 上游資訊取自本地的遠端追蹤引用。腳本不連網，所以「落後」是相對上次 fetch 的結果。
		if(!Info.IsDetached && Head.IsTracking && Head.TrackedBranch != null){
			Info.HasUpstream = true;
			Info.Upstream = Head.TrackedBranch.FriendlyName;
			var Details = Head.TrackingDetails;
			Info.Ahead = Details.AheadBy ?? 0;
			Info.Behind = Details.BehindBy;
		}
	}catch(Exception Ex){
		Info.Error = Ex.Message;
		// 讀不出來的倉庫無法保證能靠 GitUrl + Branch + Commit 還原，保守標成 dirty。
		Info.Dirty = true;
	}
	return Info;
}

// 清單的 Dirty：整體標準是「無法只靠 GitUrl + Branch + Commit 還原當時依賴的狀態」。
// 判定完全只看本地已有的遠端追蹤引用，不 fetch、不連網。
// 這會造成一種保守誤判：別臺機器推過、本地還沒 fetch 時，本地看到的 origin/<Branch>
// 仍是舊的，於是會把其實已推送的提交標成 dirty。這是刻意接受的代價；
// 要精確，應在生成清單前自行 fetch。
static bool ComputeManifestDirty(Repository Repo, RepoInfo Info, Remote? Origin, Commit? Tip){
	// 1. detached 或沒有分支名，無法指出要從哪個遠端分支還原。
	if(Info.IsDetached || Info.Branch == "" || Tip == null){
		return true;
	}
	// 2. 沒有 origin remote，連遠端位址都不完整。
	if(Origin == null){
		return true;
	}
	// 3. 遠端沒有同名分支：本地分支可能只存在這臺機器上。
	if(FindOriginBranch(Repo, Info.Branch)?.Tip == null){
		return true;
	}
	// 4. HEAD 不是遠端分支的祖先，代表有提交沒推上去。
	//    用合併基底判斷，不依賴本地有沒有設定 upstream：沒有 upstream 但遠端有分支，不算 dirty。
	if(Info.Unpushed){
		return true;
	}
	// 5. 最後才看工作區／索引：未追蹤也算，忽略檔與嵌套倉庫已在 CountChangedFiles 排除。
	return Info.ChangedFileCount > 0;
}

// 找 origin 上的同名遠端分支；沒有就回 null。
static Branch? FindOriginBranch(Repository Repo, string Branch){
	if(Branch == ""){
		return null;
	}
	return Repo.Branches["origin/"+Branch];
}

// HEAD 是否已經在 origin/<Branch> 上（含「HEAD 就是遠端分支」與「HEAD 是它的祖先」）。
// 用合併基底判斷，不依賴本地有沒有設定 upstream。
// 沒有遠端同名分支、沒有 HEAD、沒有 branch 名，一律視為未推送。
static bool IsHeadPushed(Repository Repo, string Branch, Commit? Tip){
	if(Tip == null){
		return false;
	}
	var RemoteBranch = FindOriginBranch(Repo, Branch);
	if(RemoteBranch?.Tip == null){
		return false;
	}
	var MergeBase = Repo.ObjectDatabase.FindMergeBase(Tip, RemoteBranch.Tip);
	return MergeBase != null && MergeBase.Sha == Tip.Sha;
}

// HEAD 上的標籤；多個標籤指向同一提交時按名稱排序取第一個，讓清單可重現。
// PeeledTarget 對 annotated tag 也會解析到提交，故不必區分輕量標籤與附註標籤。
static string FindHeadTag(Repository Repo){
	var Sha = Repo.Head.Tip?.Sha;
	if(Sha == null){
		return "";
	}
	var Tag = Repo.Tags
		.Where(X => X.PeeledTarget?.Sha == Sha)
		.OrderBy(X => X.FriendlyName, StringComparer.Ordinal)
		.FirstOrDefault();
	return Tag?.FriendlyName ?? "";
}

// 未提交改動的檔案數。同一路徑只算一次（rename 可能在索引與工作區各出現一條），
// 被忽略的條目不算（否則 bin、obj 會把結果全部染紅），
// 再剔掉索引中的 gitlink 與工作區中的嵌套倉庫。
static int CountChangedFiles(Repository Repo, string WorkDir){
	var GitLinks = Repo.Index
		.Where(I => I.Mode == Mode.GitLink)
		.Select(I => I.Path.Replace('\\', '/'))
		.ToHashSet(StringComparer.Ordinal);
	var Status = Repo.RetrieveStatus(new StatusOptions{
		IncludeUntracked = true,
		RecurseUntrackedDirs = true,
	});
	return Status
		.Where(E => E.State != FileStatus.Unaltered && (E.State & FileStatus.Ignored) == 0)
		.Where(E => !GitLinks.Contains(E.FilePath.Replace('\\', '/')) && !IsNestedRepo(WorkDir, E))
		.Select(E => E.FilePath)
		.Distinct(StringComparer.Ordinal)
		.Count();
}

// 判斷一條未跟蹤記錄是否就是某個獨立倉庫的根目錄。
// 這種目錄屬於嵌套倉庫，不應算成父庫的改動。.git 可能是目錄，也可能是 worktree 用的檔案。
static bool IsNestedRepo(string WorkDir, StatusEntry Entry){
	if((Entry.State & FileStatus.NewInWorkdir) == 0){
		return false;
	}
	var Dir = Path.Combine(WorkDir, Entry.FilePath);
	return Directory.Exists(Dir)
		&& (Directory.Exists(Path.Combine(Dir, ".git")) || File.Exists(Path.Combine(Dir, ".git")));
}

// 發版前的閘門：髒或沒推送就讓整次發版失敗。
static void AssertRepoUsable(string Name, RepoInfo Info){
	if(Info.HasUncommittedChanges){
		throw new InvalidOperationException($"{Name} 有未提交改動，不能發版：{Info.Dir}");
	}
	if(!Info.HasUpstream){
		throw new InvalidOperationException($"{Name} 沒有遠端分支，別臺機器取不到這個提交：{Info.Dir}");
	}
	if(Info.Ahead > 0){
		throw new InvalidOperationException($"{Name} 領先遠端 {Info.Ahead} 個提交，先推送再發版：{Info.Dir}");
	}
}

// 有界併行檢查所有庫倉；全部跑完才彙總，避免只報第一個錯誤。
static async Task AssertLibsUsable(IList<(string Name, Pth Dir)> Dirs, CT Ct){
	var Results = await MapBounded(
		Dirs,
		(D, Token) => Task.FromResult(CheckOneLibUsable(D)),
		Ct
	);
	var Failures = Results
		.Where(X => X.Error != null)
		.Select(X => X.Error!)
		.ToArray();
	if(Failures.Length > 0){
		throw new InvalidOperationException("庫倉不合格：\n  " + string.Join("\n  ", Failures));
	}
}

// 檢查單一庫倉；例外轉成字串，讓其他倉庫繼續檢查。
static (string Name, string? Error) CheckOneLibUsable((string Name, Pth Dir) D){
	try{
		var Info = ReadRepo(D.Dir, false);
		if(!Info.IsRepo){
			return (D.Name, null);
		}
		if(Info.Error != null){
			return (D.Name, $"{D.Name} 讀取失敗：{Info.Error}");
		}
		AssertRepoUsable(D.Name, Info);
		return (D.Name, null);
	}catch(Exception Ex){
		return (D.Name, $"{D.Name}：{Ex.Message}");
	}
}

// 目錄自己是不是倉庫根（.git 可為目錄或 worktree 用的檔案）。
// 不用 Repository.Discover，否則 TswgLib 下一個普通子目錄會被外層 TswgLib 倉庫認領。
static bool IsRepoRoot(Pth Dir){
	return IsDir(Dir/".git") || IsFile(Dir/".git");
}

// 空目錄判斷用 CsSh 的 Ls，連隱藏檔一起看；只有 .git 的空殼倉庫不算空。
static bool IsEmptyDir(Pth Dir){
	return !Ls(Dir).Any();
}

// TswgLib 下的子目錄清單（只取有 .git 的）。
static List<(string Name, Pth Dir)> LibDirs(){
	var Ans = new List<(string, Pth)>();
	foreach(var (Name, Dir) in CheckDirs(null)){
		if(IsRepoRoot(Dir)){
			Ans.Add((Name, Dir));
		}
	}
	return Ans;
}

// Check 要看的目錄：TswgLib 下的第一層子目錄，跳過隱藏目錄與檔案。
// 非倉庫也列進來，報告裡才看得到「這裡放著的東西沒被版控」。
static List<(string Name, Pth Dir)> CheckDirs(string? Only){
	var Ans = new List<(string, Pth)>();
	foreach(var D in LsDir(ScriptDir()).OrderBy(X => X.ToString(), StringComparer.Ordinal)){
		var Name = BaseName(D).ToString();
		if(Name.StartsWith('.')){
			continue;
		}
		if(Only != null && Name != Only){
			continue;
		}
		Ans.Add((Name, D));
	}
	if(Only != null && Ans.Count == 0){
		throw new ArgumentException($"找不到庫目錄：{Only}");
	}
	return Ans;
}

static async Task<Dictionary<string, LibEntry>> CollectLibs(CT Ct){
	// 先按目錄名排序，再併行讀；結果照輸入順序放回，字典插入順序才穩定。
	var Dirs = LibDirs()
		.OrderBy(X => X.Name, StringComparer.Ordinal)
		.ToArray();
	var Results = await MapBounded(
		Dirs,
		(D, Token) => Task.FromResult(CollectOneLib(D)),
		Ct
	);
	var Ans = new Dictionary<string, LibEntry>(StringComparer.Ordinal);
	foreach(var Result in Results){
		if(Result.Entry != null){
			Ans[Result.Name] = Result.Entry;
			continue;
		}
		// 單一庫讀不出來不讓整批崩掉；記到 stderr，stdout 的清單仍是純 JSON。
		if(Result.Error != null){
			Console.Error.WriteLine($"{Result.Name} 讀取失敗，略過：{Result.Error}");
		}
	}
	return Ans;
}

// 讀一個庫的版本資訊與套件清單；例外收在回傳值裡，交給 CollectLibs 彙總。
static (string Name, LibEntry? Entry, string? Error) CollectOneLib((string Name, Pth Dir) D){
	try{
		var Info = ReadRepo(D.Dir, false);
		if(!Info.IsRepo){
			return (D.Name, null, null);
		}
		if(Info.Error != null){
			return (D.Name, null, Info.Error);
		}
		return (D.Name, new LibEntry{
			GitUrl = Info.GitUrl,
			Branch = Info.Branch,
			Commit = Info.Commit,
			CommittedAt = Info.CommittedAt,
			Tag = Info.Tag == "" ? null : Info.Tag,
			Dirty = Info.Dirty,
			Packages = ReadPackages(D.Dir),
		}, null);
	}catch(Exception Ex){
		return (D.Name, null, Ex.Message);
	}
}

// 一個庫倉可能含多個套件（如 CsErr 下有 CsErr 與 CsErr.Results），故列成數組。
// 只收「能被別的專案引用」的專案，三條同時成立：
//   1. 沒有 <OutputType>Exe</OutputType>；
//   2. 沒有 <IsPackable>false</IsPackable>；
//   3. 路徑不在 .Test / .Bench / .Sample / Samples 之下。
// 這是依建置屬性與目錄慣例判斷，不是猜專案名稱；
// 測試專案即使編成庫也不對外，可執行專案則根本不能被引用。
// 套件名優先取 csproj 的 PackageId，其次 AssemblyName，最後用檔名。
static List<string> ReadPackages(Pth RepoDir){
	var Ans = new List<string>();
	foreach(var F in EnumerateFiles(RepoDir, "*.csproj")){
		var Text = File.ReadAllText(F);
		if(IsExeProject(Text) || IsNotPackable(Text)){
			continue;
		}
		var Name = Match(Text, "PackageId") ?? Match(Text, "AssemblyName") ?? Path.GetFileNameWithoutExtension(F);
		if(Name != null && !Ans.Contains(Name)){
			Ans.Add(Name);
		}
	}
	Ans.Sort(StringComparer.Ordinal);
	return Ans;
}

// 可執行專案不能被其他專案當庫引用，不算套件。
static bool IsExeProject(string Text){
	return string.Equals(Match(Text, "OutputType"), "Exe", StringComparison.OrdinalIgnoreCase);
}

// 專案自己宣告不打包時尊重它，即使它有 PackageId。
static bool IsNotPackable(string Text){
	return string.Equals(Match(Text, "IsPackable"), "false", StringComparison.OrdinalIgnoreCase);
}

static string? Match(string Text, string Tag){
	var M = Regex.Match(Text, "<"+Tag+">([^<]+)</"+Tag+">");
	return M.Success ? M.Groups[1].Value.Trim() : null;
}

static IEnumerable<string> EnumerateFiles(Pth Root, string Pattern){
	foreach(var F in Directory.EnumerateFiles(Root.ToString(), Pattern, SearchOption.AllDirectories)){
		var Rel = Path.GetRelativePath(Root.ToString(), F).Replace('\\', '/');
		if(Rel.Contains("/bin/") || Rel.Contains("/obj/") || Rel.StartsWith("bin/") || Rel.StartsWith("obj/")){
			continue;
		}
		// 測試、基準與示例專案不是對外發布的套件；這裡先擋目錄，ReadPackages 再按建置屬性擋。
		var Seg = Rel.Split('/');
		if(Seg.Any(X => X.Contains(".Test") || X.Contains(".Bench") || X.Contains(".Sample") || X == "Samples")){
			continue;
		}
		yield return F;
	}
}

// ── 檢查報告 ────────────────────────────────────────────────

// 把檢查結果依問題分節印出；沒有內容的分節整節略過，避免輸出大量空標題。
static void PrintCheckReport(Pth Root, RepoInfo[] States, bool ReportOnly){
	var Repos = States.Where(S => S.IsRepo && S.Error == null).ToArray();
	var NotRepos = States.Where(S => !S.IsRepo).ToArray();
	var Failed = States.Where(S => S.Error != null).ToArray();

	Echo($"根目錄 {Root}");
	Echo($"共 {States.Length} 個目錄，其中 {Repos.Length} 個是 git 倉庫");
	Echo("");

	// 非 master、分離頭部、沒有上游都放在同一節：對發版來說它們是同一類問題
	// ——別人不知道該從哪個分支取這次提交。其中只有「沒有上游」會讓閘門失敗。
	var BranchIssues = Repos
		.Where(S => S.IsDetached || S.Branch != "master" || !S.HasUpstream)
		.Select(S => S.IsDetached
			? $"{S.Name}  頭部已分離" + (S.HasUpstream ? "" : "，未設定上游")
			: $"{S.Name}  分支 {S.Branch}" + (S.HasUpstream ? "" : "，未設定上游"))
		.ToArray();

	// 只要有任何一條未提交的改動就算，包括未跟蹤的檔案。
	var Dirty = Repos
		.Where(S => S.ChangedFileCount > 0)
		.Select(S => $"{S.Name}  {S.ChangedFileCount} 個檔案")
		.ToArray();

	// 落後提交數大於零才算；等於零或沒有上游（無法比較）都不列出。
	var Behind = Repos
		.Where(S => S.Behind is > 0)
		.Select(S => $"{S.Name}  落後 {S.Behind} 個提交於 {S.Upstream}")
		.ToArray();

	// 領先上游同樣不影響別臺機器取到「已推送的部分」，
	// 但這次要發的提交還沒推上去，所以它會讓閘門失敗，必須列出來讓人有線索。
	var Ahead = Repos
		.Where(S => S.Ahead > 0)
		.Select(S => $"{S.Name}  領先 {S.Ahead} 個提交於 {S.Upstream}")
		.ToArray();

	PrintSection("分支不是 master（含 detached、未設定上游）", BranchIssues);
	PrintSection("有未提交的改動", Dirty);
	PrintSection("落後於上游", Behind);
	PrintSection("領先上游", Ahead);
	PrintSection("讀取失敗", Failed.Select(S => $"{S.Name}  {S.Error}").ToArray());
	PrintSection("不是 git 倉庫", NotRepos.Select(S => S.Name).ToArray());

	// 一個庫可能同時命中多類問題，不合格數按去重後的倉庫數算。
	var GateFailures = Repos.Count(S => S.ChangedFileCount > 0 || !S.HasUpstream || S.Ahead > 0);
	if(GateFailures == 0){
		Echo("閘門：全部庫倉合格（沒有未提交改動、都有上游分支、都沒有領先上游）。");
	}else{
		Echo($"閘門：{GateFailures} 個庫倉不合格（有未提交改動 / 沒有上游分支 / 領先上游）。");
		if(!ReportOnly){
			Environment.ExitCode = 1;
		}
	}
	if(ReportOnly){
		Echo("--report-only：只印報告，不設定退出碼。");
	}
	Echo("註：落後判斷基於本地遠端追蹤引用，本次沒有 fetch；嵌套的獨立倉庫（gitlink）不計入未提交改動。");
}

// 印出一個分節；沒有內容時整節略過。
static void PrintSection(string Title, string[] Lines){
	if(Lines.Length == 0){
		return;
	}
	Echo($"{Title} ({Lines.Length})");
	foreach(var Line in Lines){
		Echo("  " + Line);
	}
	Echo("");
}

// ── 輸出 ────────────────────────────────────────────────────

// 產生清單 JSON；GeneratedAt 只在根目錄寫一次，有產品資訊時才寫 Product 段。
static string BuildManifestJson(
	Dictionary<string, LibEntry> Libs, string GeneratedAt,
	string? ProductName = null, RepoInfo? ProductRepo = null
){
	var M = new Manifest{GeneratedAt = GeneratedAt, TswgLib = Libs};
	if(ProductName != null && ProductRepo != null){
		M.Product = new ProductEntry{
			Dir = ProductName,
			GitUrl = ProductRepo.GitUrl,
			Branch = ProductRepo.Branch,
			Commit = ProductRepo.Commit,
			CommittedAt = ProductRepo.CommittedAt,
			Tag = ProductRepo.Tag == "" ? null : ProductRepo.Tag,
			Dirty = ProductRepo.Dirty,
		};
	}
	return JsonSerializer.Serialize(M, new JsonSerializerOptions{
		WriteIndented = true,
		Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
	});
}

// 寫一份清單到檔案；目錄不存在就先建。
static async Task WriteManifest(
	Pth Path, Dictionary<string, LibEntry> Libs, CT Ct, string GeneratedAt,
	string? ProductName = null, RepoInfo? ProductRepo = null
){
	await WriteTextFile(Path, BuildManifestJson(Libs, GeneratedAt, ProductName, ProductRepo), Ct);
}

// 寫文字檔；目錄不存在就先建，讓 --out 指到還不存在的子目錄也能用。
static async Task WriteTextFile(Pth Path, string Text, CT Ct){
	var Dir = DirName(Path);
	if(!IsDir(Dir)){
		await Mkdir(Dir, Ct);
	}
	await Write(Path, Text, Ct);
}

// 時間統一帶時區；零時區輸出 Z，其餘輸出 ±HH:MM。
// *毫秒只在真的有值時才寫*：git 的提交時刻精確到秒，硬寫 `.000` 只是噪音；
// 而 GeneratedAt 是當下時刻，有毫秒就保留。
static string MkIsoTime(DateTimeOffset T){
	var Pattern = T.Millisecond == 0
		? "yyyy-MM-ddTHH:mm:ss"
		: "yyyy-MM-ddTHH:mm:ss.fff";
	return T.Offset == TimeSpan.Zero
		? T.ToString(Pattern) + "Z"
		: T.ToString(Pattern+"zzz");
}

// ── 導出 ────────────────────────────────────────────────────

// 用 git archive 只導出被追蹤的文件；不含 .git，也不含未追蹤的文件。
//
// 這裡是全腳本唯一仍呼叫外部 git 的地方。原因是 git archive 會套用
// .gitattributes 的 export-ignore 與 eol/working-tree-encoding 等過濾規則，
// LibGit2Sharp 沒有等價 API；自己遍歷 index 再寫檔會漏掉這些規則，
// 導出的源碼包就可能與 `git archive` 的結果不一致。
// 只讀 HEAD，不產生任何寫入倉庫的操作。
static async Task ExportRepo(Pth Repo, Pth Dest, CT Ct){
	if(!IsDir(Dest)){
		await Mkdir(Dest, Ct);
	}
	var Tar = (Pth)Path.Combine(Path.GetTempPath(), "tswg-arc-"+Guid.NewGuid().ToString("N")+".tar");
	try{
		var R = await TryCmd("git", ["-C", (string)Repo, "archive", "--format=tar", "-o", (string)Tar, "HEAD"]).Out(Ct);
		if(!R.IsSuccess){
			throw new InvalidOperationException($"git archive 失敗：{Repo}");
		}
		var X = await TryCmd("tar", ["-xf", (string)Tar, "-C", (string)Dest]).Out(Ct);
		if(!X.IsSuccess){
			throw new InvalidOperationException($"解開 tar 失敗：{Tar}");
		}
	}finally{
		if(IsFile(Tar)){
			await Rm(Tar, Ct);
		}
	}
}

// 有界併行導出多個倉庫；全部跑完才彙總，任何一個失敗都帶上倉庫名。
static async Task ExportReposBounded(IEnumerable<(string Name, Pth Repo, Pth Dest)> Items, CT Ct){
	var Results = await MapBounded(
		Items,
		async (Item, Token) => {
			try{
				await ExportRepo(Item.Repo, Item.Dest, Token);
				return (string?)null;
			}catch(Exception Ex){
				return $"{Item.Name}：{Ex.Message}";
			}
		},
		Ct
	);
	var Failures = Results
		.Where(X => X != null)
		.Select(X => X!)
		.ToArray();
	if(Failures.Length > 0){
		throw new InvalidOperationException("導出失敗：\n  " + string.Join("\n  ", Failures));
	}
}

// https://github.com/owner/repo(.git) 與 git@github.com:owner/repo(.git) 統一成前者。
static string NormalizeGitUrl(string Url){
	var S = Url.Trim();
	if(S.StartsWith("git@")){
		var Rest = S.Substring(4);
		var Idx = Rest.IndexOf(':');
		if(Idx > 0){
			S = "https://" + Rest.Substring(0, Idx) + "/" + Rest.Substring(Idx+1);
		}
	}
	if(S.EndsWith(".git")){
		S = S[..^4];
	}
	return S;
}

// ── 參數 ────────────────────────────────────────────────────

// 只認 --名 值 與 --名（旗標）兩種寫法；未知參數直接報錯，避免以為傳了其實沒生效。
static Dictionary<string, string> ParseOpts(IList<string> A){
	var Ans = new Dictionary<string, string>(StringComparer.Ordinal);
	for(var I = 0; I < A.Count; I++){
		var S = A[I];
		if(!S.StartsWith("--")){
			throw new ArgumentException($"不認識的參數：{S}");
		}
		var K = S.Substring(2);
		if(I + 1 < A.Count && !A[I+1].StartsWith("--")){
			Ans[K] = A[++I];
		}else{
			Ans[K] = "";
		}
	}
	return Ans;
}

static void PrintUsage(){
	Console.Error.WriteLine("用法：dotnet TswgLib.cs <命令> [參數]");
	Console.Error.WriteLine("  check    [--lib <庫目錄名>] [--report-only]");
	Console.Error.WriteLine("  ver-info [--out <檔案>]");
	Console.Error.WriteLine("  archive  --out <目錄>");
	Console.Error.WriteLine("  bundle   --product <產品倉根目錄> --out <目錄> [--product-manifest <檔案>] [--skip-check]");
	Console.Error.WriteLine("  submod   pull [--dry-run] [--stage]");
	Console.Error.WriteLine("  submod   add <目錄> [--dry-run] [--no-stage] [--allow-unpushed]");
	Console.Error.WriteLine("  submod   sync -f");
}

// ── 資料型別 ────────────────────────────────────────────────
//
// 以下型別宣告必須放在檔案最後：file-based app 走的是頂級語句（top-level statements），
// 頂級語句必須排在所有型別宣告之前（CS8803）。.csx 版允許型別穿插在語句中，
// 這裡只是把宣告原樣搬到檔尾，語意不變。

// submod pull 的一個倉庫計畫。Register/Init/Pull 可同時成立（例如新倉庫既要註冊也要 pull）。
sealed class SubmodPullPlan{
	public string Name = "";
	public string Path = "";
	public Pth Dir;
	public string Url = "";
	public string Branch = "";
	public bool Register;
	public bool Init;
	public bool Pull;
	public bool IsDetached;
	public bool Dirty;
	public bool HeadChanged;
	public string? Failure;
	// 實際執行後的結果；併行階段只寫這裡，最後才按名稱排序印出。
	public string? Result;
	public string? Detail;
	public string? StderrTail;
}

// submod sync 的一個子倉工作項。Dir 與 Name 由 .gitmodules 的 path 決定，
// 併行階段只寫自己的欄位，全部跑完才按 Name 排序統一輸出。
sealed class SubmodSyncTask{
	public string Name = "";
	public Pth Dir;
	// 實際用來對齊的分支；.gitmodules 沒寫時會補成該倉的當前分支。
	public string Branch = "";
	public string BeforeSha = "";
	public string AfterSha = "";
	// BeforeSha 與 AfterSha 不同才為 true；相同時輸出會標「已是遠端最新」。
	public bool Changed;
	// 非空表示這個倉庫同步失敗；失敗不影響其他倉庫。
	public string? Failure;
}

// .gitmodules 的一條；Name 是 section 名，Path 是 path 值。
sealed class GitmodulesEntry{
	public string Name = "";
	public string Path = "";
	public string Url = "";
	public string Branch = "";
}

// 一個倉庫的快照。IsRepo 為 false 表示目錄不是倉庫；
// Error 非空表示打開或讀取時出錯，此時其餘欄位可能只填了一部分。
sealed class RepoInfo{
	public string Name = "";
	public string Dir = "";
	public bool IsRepo;
	public string? Error;
	public string GitUrl = "";
	public string Branch = "";
	public bool IsDetached;
	public string Commit = "";
	// 該提交的提交時刻（ISO 8601，帶時區偏移）。*與 Commit 成對*：
	// 提交只說「哪一份」，時刻說「什麼時候的」。用 committer 時間。
	public string CommittedAt = "";
	public string Tag = "";
	// 閘門用的「工作區／索引與 HEAD 不一致」；只看未提交改動。
	public bool HasUncommittedChanges;
	public int ChangedFileCount;
	// 清單用的完整判定：未提交、未推送、或遠端根本沒有這個分支，任一成立即 dirty。
	public bool Dirty;
	// HEAD 不在 origin/<Branch> 上，或根本沒有這個遠端分支。
	public bool Unpushed;
	public bool HasUpstream;
	public string? Upstream;
	public int Ahead;
	public int? Behind;
}

// 清單裡一個庫的條目；Tag 與 Dirty 在「不需要」時從輸出裡省略。
sealed class LibEntry{
	public string GitUrl{get;set;} = "";
	public string Branch{get;set;} = "";
	public string Commit{get;set;} = "";
	// 該提交的提交時刻（ISO 8601，帶時區偏移）；與 Commit 成對。
	public string CommittedAt{get;set;} = "";
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string? Tag{get;set;}
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
	public bool Dirty{get;set;}
	public List<string> Packages{get;set;} = new();
}

// 清單裡產品倉的那一段。
// *語義版本不在這裡*：那是產品自己的事，記在產品目錄的 manifest 裡；
// 這份清單只回答「用了哪一份代碼」，故只記提交與提交時刻。
sealed class ProductEntry{
	public string Dir{get;set;} = "";
	public string GitUrl{get;set;} = "";
	public string Branch{get;set;} = "";
	public string Commit{get;set;} = "";
	public string CommittedAt{get;set;} = "";
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string? Tag{get;set;}
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
	public bool Dirty{get;set;}
}

// 版本清單的根；TswgLib 段按目錄名排序後寫入，Product 段只有 bundle 才會有。
sealed class Manifest{
	public string GeneratedAt{get;set;} = "";
	public ProductEntry? Product{get;set;}
	public Dictionary<string, LibEntry> TswgLib{get;set;} = new();
}
