#r "nuget: Tsinswreng.CsSh, 0.3.0-alpha"
#nullable enable
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Tsinswreng.CsSh;
using static Tsinswreng.CsSh.ShGlobal;
using CT = System.Threading.CancellationToken;

// TswgLib 管理腳本。
//
// 用途：把「這次建置用了哪些庫、哪個提交」記成一份可重建的清單，
// 並按清單輸出源碼。
// 本腳本只管 TswgLib 本身與「產品倉 + TswgLib」的合成，不碰任何遠端倉庫的寫操作。
//
// 用法（在本目錄或任何目錄執行都一樣，路徑以腳本所在目錄為準）：
//   dotnet-script manage.csx -- Check
//   dotnet-script manage.csx -- VerInfo --out <檔案>
//   dotnet-script manage.csx -- Archive --out <目錄>
//   dotnet-script manage.csx -- Bundle --product <產品倉根目錄> --out <目錄> [--semver 0.1.0] [--skip-check]
//
// 各命令的產物：
//   Check    只檢查，不寫檔。列出每個庫倉的分支、是否乾淨、是否已推送。
//   VerInfo  寫一份只有 TswgLib 的版本清單 JSON。
//   Archive  輸出 <out>/TswgLib/<庫目錄>/... 與 <out>/manifest.json，不壓縮。
//   Bundle   輸出 <out>/<產品名>-<版本>-src.tar.gz 與同名 .manifest.json。
//            壓縮包內是 <產品名>/、TswgLib/<庫目錄>/ 與 manifest.json，不含任何 .git。

CT Ct = default;

// TswgLib 目錄就是本腳本所在目錄。
var Here = CsxDir();
var Cmd = Args.Count > 0 ? Args[0] : "Help";
var Rest = Args.Skip(1).ToList();

switch(Cmd){
	case "Check":
		await DoCheck(Rest, Ct);
		break;
	case "VerInfo":
		await DoVerInfo(Rest, Ct);
		break;
	case "Archive":
		await DoArchive(Rest, Ct);
		break;
	case "Bundle":
		await DoBundle(Rest, Ct);
		break;
	default:
		PrintUsage();
		break;
}

// ── 命令實現 ────────────────────────────────────────────────

// 逐個庫倉檢查：是不是 git 倉庫、有沒有遠端分支、有沒有未提交改動、有沒有未推送的提交。
// 有任何一項不合格就以退出碼 1 結束，方便發版前當閘門用。
static async Task DoCheck(IList<string> A, CT Ct){
	var Opts = ParseOpts(A);
	var Only = Opts.TryGetValue("lib", out var L) ? L : null;
	var Bad = 0;
	foreach(var (Name, Dir) in LibDirs()){
		if(Only != null && Name != Only){
			continue;
		}
		var Info = await ReadRepo(Dir, Ct);
		if(Info == null){
			Echo($"{Name}: 不是 git 倉庫，跳過。");
			continue;
		}
		var Marks = new List<string>();
		if(!Info.HasUpstream){
			Marks.Add("無遠端分支");
		}
		if(Info.Dirty){
			Marks.Add("有未提交改動");
		}
		if(Info.Ahead > 0){
			Marks.Add($"領先遠端 {Info.Ahead} 個提交");
		}
		if(Marks.Count == 0){
			Echo($"{Name}: OK  {Info.Branch}  {Info.Commit[..Math.Min(7, Info.Commit.Length)]}");
		}else{
			Bad++;
			Echo($"{Name}: {string.Join("、", Marks)}");
		}
	}
	if(Bad > 0){
		Echo($"{Bad} 個庫倉不合格。");
		Environment.ExitCode = 1;
	}
}

// 寫一份只有 TswgLib 的版本清單。
static async Task DoVerInfo(IList<string> A, CT Ct){
	var Opts = ParseOpts(A);
	var Out = Opts.TryGetValue("out", out var O) ? O : (string)(CsxDir()/"manifest.json");
	var BuildAt = MkIsoTime(DateTimeOffset.Now);
	var Libs = await CollectLibs(BuildAt, Ct);
	await WriteManifest(Out, Libs, Ct);
	Echo($"已寫出 {Out}（{Libs.Count} 個庫）");
}

// 輸出 TswgLib 的源碼文件夾，不壓縮。
// 解開後的佈局是 <out>/TswgLib/<庫目錄>/...，可直接把 <out>/TswgLib 當 TswgLib 用。
static async Task DoArchive(IList<string> A, CT Ct){
	var Opts = ParseOpts(A);
	if(!Opts.TryGetValue("out", out var Out)){
		throw new ArgumentException("Archive 需要 --out <目錄>");
	}
	var BuildAt = MkIsoTime(DateTimeOffset.Now);
	var Libs = await CollectLibs(BuildAt, Ct);
	var Root = (Pth)Out;
	await Mkdir(Root, Ct);
	foreach(var (Name, Dir) in LibDirs()){
		await ExportRepo(Dir, Root/"TswgLib"/Name, Ct);
	}
	await WriteManifest(Root/"manifest.json", Libs, Ct);
	Echo($"已輸出 TswgLib 源碼到 {Root}/TswgLib（{Libs.Count} 個庫）");
}

// 產品倉 + TswgLib 合成一份 tar.gz，並在旁寫一份完整版本清單。
// 產品倉的目錄名用產品倉根目錄的名字；解開後 <產品名>/ 與 TswgLib/ 同級。
static async Task DoBundle(IList<string> A, CT Ct){
	var Opts = ParseOpts(A);
	if(!Opts.TryGetValue("product", out var ProductRaw)){
		throw new ArgumentException("Bundle 需要 --product <產品倉根目錄>");
	}
	if(!Opts.TryGetValue("out", out var OutRaw)){
		throw new ArgumentException("Bundle 需要 --out <目錄>");
	}
	var Product = FullPath((Pth)ProductRaw);
	var ProductName = BaseName(Product).ToString();
	var SemVer = Opts.TryGetValue("semver", out var V) ? V : "";
	var SkipCheck = Opts.ContainsKey("skip-check");

	if(!IsDir(Product)){
		throw new DirectoryNotFoundException($"產品倉目錄不存在：{Product}");
	}
	var ProductRepo = await ReadRepo(Product, Ct);
	if(ProductRepo == null){
		throw new InvalidOperationException($"產品倉不是 git 倉庫：{Product}");
	}
	if(!SkipCheck){
		AssertRepoUsable(ProductName, ProductRepo);
		foreach(var (Name, Dir) in LibDirs()){
			var Info = await ReadRepo(Dir, Ct);
			if(Info == null){
				continue;
			}
			AssertRepoUsable(Name, Info);
		}
	}

	var BuildAt = MkIsoTime(DateTimeOffset.Now);
	var Libs = await CollectLibs(BuildAt, Ct);
	var Out = (Pth)OutRaw;
	await Mkdir(Out, Ct);

	// 先在 out 下建暫存目錄，全部導出後再打包，最後刪掉暫存。
	var Stamp = DateTime.Now.ToString("yyyyMMddHHmmssfff");
	var Stage = Out/("_stage-"+Stamp);
	await Mkdir(Stage, Ct);
	try{
		await ExportRepo(Product, Stage/ProductName, Ct);
		foreach(var (Name, Dir) in LibDirs()){
			await ExportRepo(Dir, Stage/"TswgLib"/Name, Ct);
		}
		var ManifestPath = Stage/"manifest.json";
		await WriteManifest(ManifestPath, Libs, Ct, ProductName, ProductRepo, SemVer, BuildAt);

		var BaseNameNoExt = SemVer == "" ? $"{ProductName}-src" : $"{ProductName}-{SemVer}-src";
		var TarPath = Out/(BaseNameNoExt+".tar.gz");
		// -czf 直接產生 gzip；內容只有上面三個目錄與 manifest，沒有任何 .git。
		var R = await TryCmd("tar", ["-czf", (string)TarPath, "-C", (string)Stage, "."]).Out(Ct);
		if(!R.IsSuccess){
			throw new InvalidOperationException($"tar 失敗，退出碼 {R.ExitCode}");
		}
		await Cp(ManifestPath, Out/(BaseNameNoExt+".manifest.json"), Ct);
		Echo($"已輸出 {TarPath}");
		Echo($"清單 {Out/(BaseNameNoExt+".manifest.json")}");
	}finally{
		await Rm(Stage, Ct);
	}
}

// ── 倉庫資訊 ────────────────────────────────────────────────

sealed class RepoInfo{
	public string Dir = "";
	public string GitUrl = "";
	public string Branch = "";
	public string Commit = "";
	public string Tag = "";
	public bool Dirty;
	public bool HasUpstream;
	public int Ahead;
}

// 讀取一個倉庫的來源與狀態；不是 git 倉庫時回傳 null。
static async Task<RepoInfo?> ReadRepo(Pth Dir, CT Ct){
	var Top = await Git(Dir, ["rev-parse", "--show-toplevel"], Ct);
	if(Top.Code != 0){
		return null;
	}
	var Info = new RepoInfo{Dir = (string)Dir};
	Info.GitUrl = NormalizeGitUrl((await Git(Dir, ["remote", "get-url", "origin"], Ct)).Out);
	Info.Commit = (await Git(Dir, ["rev-parse", "HEAD"], Ct)).Out;
	var Branch = (await Git(Dir, ["rev-parse", "--abbrev-ref", "HEAD"], Ct)).Out;
	Info.Branch = Branch == "HEAD" ? "" : Branch;
	var Tag = await Git(Dir, ["describe", "--tags", "--exact-match"], Ct);
	Info.Tag = Tag.Code == 0 ? Tag.Out : "";
	var Status = await Git(Dir, ["status", "--porcelain"], Ct);
	Info.Dirty = Status.Out.Length > 0;
	var Upstream = await Git(Dir, ["rev-parse", "--abbrev-ref", "--symbolic-full-name", "@{u}"], Ct);
	Info.HasUpstream = Upstream.Code == 0 && Upstream.Out.Length > 0;
	if(Info.HasUpstream){
		var Ahead = await Git(Dir, ["rev-list", "--count", "@{u}..HEAD"], Ct);
		Info.Ahead = int.TryParse(Ahead.Out, out var N) ? N : 0;
	}
	return Info;
}

// 發版前的閘門：髒或沒推送就讓整次發版失敗。
static void AssertRepoUsable(string Name, RepoInfo Info){
	if(Info.Dirty){
		throw new InvalidOperationException($"{Name} 有未提交改動，不能發版：{Info.Dir}");
	}
	if(!Info.HasUpstream){
		throw new InvalidOperationException($"{Name} 沒有遠端分支，別臺機器取不到這個提交：{Info.Dir}");
	}
	if(Info.Ahead > 0){
		throw new InvalidOperationException($"{Name} 領先遠端 {Info.Ahead} 個提交，先推送再發版：{Info.Dir}");
	}
}

// TswgLib 下的子目錄清單（只取有 .git 的）。
static List<(string Name, Pth Dir)> LibDirs(){
	var Ans = new List<(string, Pth)>();
	foreach(var D in LsDir(CsxDir()).OrderBy(X => X.ToString(), StringComparer.Ordinal)){
		if(IsDir(D/".git") || IsFile(D/".git")){
			Ans.Add((BaseName(D).ToString(), D));
		}
	}
	return Ans;
}

static async Task<Dictionary<string, LibEntry>> CollectLibs(string BuildAt, CT Ct){
	var Ans = new Dictionary<string, LibEntry>(StringComparer.Ordinal);
	foreach(var (Name, Dir) in LibDirs()){
		var Info = await ReadRepo(Dir, Ct);
		if(Info == null){
			continue;
		}
		Ans[Name] = new LibEntry{
			GitUrl = Info.GitUrl,
			Branch = Info.Branch,
			Commit = Info.Commit,
			Tag = Info.Tag == "" ? null : Info.Tag,
			Packages = ReadPackages(Dir),
			BuildAt = BuildAt,
		};
	}
	return Ans;
}

// 一個庫倉可能含多個套件（如 CsErr 下有 CsErr 與 CsErr.Results），故列成數組。
// 套件名優先取 csproj 的 PackageId，其次 AssemblyName，最後用檔名。
static List<string> ReadPackages(Pth RepoDir){
	var Ans = new List<string>();
	foreach(var F in EnumerateFiles(RepoDir, "*.csproj")){
		var Text = File.ReadAllText(F);
		var Name = Match(Text, "PackageId") ?? Match(Text, "AssemblyName") ?? Path.GetFileNameWithoutExtension(F);
		if(Name != null && !Ans.Contains(Name)){
			Ans.Add(Name);
		}
	}
	Ans.Sort(StringComparer.Ordinal);
	return Ans;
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
		// 測試與示例專案不是對外發布的套件，不列進清單。
		var Seg = Rel.Split('/');
		if(Seg.Any(X => X.Contains(".Test") || X.Contains(".Sample") || X == "Samples")){
			continue;
		}
		yield return F;
	}
}

// ── 輸出 ────────────────────────────────────────────────────

sealed class LibEntry{
	public string GitUrl{get;set;} = "";
	public string Branch{get;set;} = "";
	public string Commit{get;set;} = "";
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string? Tag{get;set;}
	public List<string> Packages{get;set;} = new();
	public string BuildAt{get;set;} = "";
}

sealed class ProductEntry{
	public string Dir{get;set;} = "";
	public string GitUrl{get;set;} = "";
	public string Branch{get;set;} = "";
	public string Commit{get;set;} = "";
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string? Tag{get;set;}
	public string SemVer{get;set;} = "";
	public string BuildAt{get;set;} = "";
}

sealed class Manifest{
	public ProductEntry? Product{get;set;}
	public Dictionary<string, LibEntry> TswgLib{get;set;} = new();
}

// 寫一份清單；有產品資訊時寫完整清單，否則只寫 TswgLib 段。
static async Task WriteManifest(
	Pth Path, Dictionary<string, LibEntry> Libs, CT Ct,
	string? ProductName = null, RepoInfo? ProductRepo = null, string? SemVer = null, string? BuildAt = null
){
	var M = new Manifest{TswgLib = Libs};
	if(ProductName != null && ProductRepo != null){
		M.Product = new ProductEntry{
			Dir = ProductName,
			GitUrl = ProductRepo.GitUrl,
			Branch = ProductRepo.Branch,
			Commit = ProductRepo.Commit,
			Tag = ProductRepo.Tag == "" ? null : ProductRepo.Tag,
			SemVer = SemVer ?? "",
			BuildAt = BuildAt ?? MkIsoTime(DateTimeOffset.Now),
		};
	}
	var Json = JsonSerializer.Serialize(M, new JsonSerializerOptions{
		WriteIndented = true,
		Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
	});
	var Dir = DirName(Path);
	if(!IsDir(Dir)){
		await Mkdir(Dir, Ct);
	}
	await Write(Path, Json, Ct);
}

// 時間統一帶時區；零時區輸出 Z，其餘輸出 ±HH:MM。
static string MkIsoTime(DateTimeOffset T){
	return T.Offset == TimeSpan.Zero
		? T.ToString("yyyy-MM-ddTHH:mm:ss.fff") + "Z"
		: T.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz");
}

// ── git 與 tar ─────────────────────────────────────────────

// 執行 git 並取回 stdout；不因非零退出碼拋錯，交由呼叫方判斷。
static async Task<(string Out, int Code)> Git(Pth Dir, IList<string> A, CT Ct){
	var L = new List<string>{"-C", (string)Dir};
	L.AddRange(A);
	var R = await TryCmd("git", L).Text(Ct);
	return (R.Stdout.Trim(), R.Exit.ExitCode);
}

// 用 git archive 只導出被追蹤的文件；不含 .git，也不含未追蹤的文件。
static async Task ExportRepo(Pth Repo, Pth Dest, CT Ct){
	if(!IsDir(Dest)){
		await Mkdir(Dest, Ct);
	}
	var Tar = (Pth)Path.Combine(Path.GetTempPath(), "tswg-arc-"+Guid.NewGuid().ToString("N")+".tar");
	try{
		var R = await Git(Repo, ["archive", "--format=tar", "-o", (string)Tar, "HEAD"], Ct);
		if(R.Code != 0){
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
	Console.Error.WriteLine("用法：dotnet-script manage.csx -- <命令> [參數]");
	Console.Error.WriteLine("  Check   [--lib <庫目錄名>]");
	Console.Error.WriteLine("  VerInfo [--out <檔案>]");
	Console.Error.WriteLine("  Archive --out <目錄>");
	Console.Error.WriteLine("  Bundle  --product <產品倉根目錄> --out <目錄> [--semver 0.1.0] [--skip-check]");
}
