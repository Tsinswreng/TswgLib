#r "nuget: Tsinswreng.CsSh, 0.3.0-alpha"
#r "nuget: LibGit2Sharp, 0.32.0"
#nullable enable
using LibGit2Sharp;
using Tsinswreng.CsSh;
using static Tsinswreng.CsSh.ShGlobal;
using CT = System.Threading.CancellationToken;
CT Ct = default;

// 檢查 TswgLib 下每個庫的狀態，列出三類需要處理的倉庫：
// 1. 當前分支不是 master；
// 2. 有未提交的改動；
// 3. 落後於已設定的上游分支。
// 其中 _Tswg、_Note 這類嵌套的獨立倉庫（gitlink）算別人的事，不計入父庫的未提交改動。
// 每個倉庫各自開一個 Repository，工作丟到執行緒池，最後用 Task.WhenAll 一次等齊。
var Root = CsxDir();

// 只取目錄，並跳過 .git 這類隱藏目錄；同層的 Sync.csx 這類檔案也不參與檢查。排序只是為了輸出穩定。
var Dirs = LsDir(Root)
	.Where(D => !BaseName(D).Value.StartsWith('.'))
	.OrderBy(D => D.Value, StringComparer.Ordinal)
	.ToArray();

var Tasks = Dirs.Select(Dir => Task.Run(() => InspectRepo(Dir), Ct)).ToArray();
var States = await Task.WhenAll(Tasks);

PrintReport(Root, States);

/// 讀取單一倉庫的狀態。
/// 單個倉庫出錯只記錄在回傳值，不影響其他倉庫的檢查。
RepoState InspectRepo(Pth Dir){
	var Name = BaseName(Dir);
	try{
		// 目錄不是倉庫時標記為非倉庫，不視為錯誤。
		if(!Repository.IsValid(Dir)){
			return new(Name, false, "", false, null, null, 0, null);
		}
		using var Repo = new Repository(Dir);
		var Head = Repo.Head;

		// 分離頭部沒有分支名，單獨標示，否則取當前分支的短名。
		var IsDetached = Repo.Info.IsHeadDetached;
		var Branch = IsDetached ? "(detached)" : Head.FriendlyName;

		// 索引中以 gitlink 記錄的嵌套倉庫屬於獨立倉庫，父庫不為它的狀態負責，先收集起來備查。
		// 索引路徑固定用正斜線，status 條目用原生分隔符，比對前先統一。
		var GitLinks = Repo.Index
			.Where(I => I.Mode == Mode.GitLink)
			.Select(I => I.Path.Replace('\\', '/'))
			.ToHashSet(StringComparer.Ordinal);

		// 未提交改動按路徑去重，避免同一個 rename 在索引與工作區各算一次；
		// 略過被忽略與未變動的條目，否則 bin、obj 之類會把結果全部染紅；
		// 再剔掉嵌套倉庫本身，理由同上。
		var WorkDir = Repo.Info.WorkingDirectory;
		var Status = Repo.RetrieveStatus(new StatusOptions{
			IncludeUntracked = true,
			RecurseUntrackedDirs = true,
		});
		var Changed = Status
			.Where(E => E.State != FileStatus.Unaltered && (E.State & FileStatus.Ignored) == 0)
			.Where(E => !GitLinks.Contains(E.FilePath.Replace('\\', '/')) && !IsNestedRepo(WorkDir, E))
			.Select(E => E.FilePath)
			.Distinct(StringComparer.Ordinal)
			.Count();

		// 上游資訊取自本地的遠端追蹤引用。腳本不連網，所以「落後」是相對上次 fetch 的結果。
		string? Upstream = null;
		int? BehindBy = null;
		if(!IsDetached && Head.IsTracking && Head.TrackedBranch is not null){
			Upstream = Head.TrackedBranch.FriendlyName;
			BehindBy = Head.TrackingDetails.BehindBy;
		}

		return new(Name, true, Branch, IsDetached, Upstream, BehindBy, Changed, null);
	}
	catch(Exception Ex){
		return new(Name, true, "", false, null, null, 0, Ex.Message);
	}
}

/// 判斷一條未跟蹤記錄是否就是某個獨立倉庫的根目錄。
/// 這種目錄屬於嵌套倉庫，不應算成父庫的改動。.git 可能是目錄，也可能是 worktree 用的檔案。
bool IsNestedRepo(string WorkDir, StatusEntry Entry){
	if((Entry.State & FileStatus.NewInWorkdir) == 0){
		return false;
	}
	var Dir = Path.Combine(WorkDir, Entry.FilePath);
	return Directory.Exists(Dir)
		&& (Directory.Exists(Path.Combine(Dir, ".git")) || File.Exists(Path.Combine(Dir, ".git")));
}

/// 把檢查結果依三類問題分節印出，最後給一行總結。
void PrintReport(Pth Root, RepoState[] States){
	var Repos = States.Where(S => S.IsRepo && S.Error is null).ToArray();
	var NotRepos = States.Where(S => !S.IsRepo).ToArray();
	var Failed = States.Where(S => S.Error is not null).ToArray();

	Echo($"根目錄 {Root}");
	Echo($"共 {States.Length} 個目錄，其中 {Repos.Length} 個是 git 倉庫");
	Echo("");

	// 分支不是 master，包含分離頭部這種沒有分支名的情況。
	var NotMaster = Repos
		.Where(S => S.IsDetached || S.Branch != "master")
		.Select(S => S.IsDetached
			? $"{S.Name}  頭部已分離"
			: $"{S.Name}  分支 {S.Branch}" + (S.Upstream is null ? "，未設定上游" : ""))
		.ToArray();

	// 只要有任何一條未提交的改動就算，包括未跟蹤的檔案。
	var Dirty = Repos
		.Where(S => S.ChangedFileCount > 0)
		.Select(S => $"{S.Name}  {S.ChangedFileCount} 個檔案")
		.ToArray();

	// 落後提交數大於零才算，等於零或無法比較（沒有上游）都不列出。
	var Behind = Repos
		.Where(S => S.BehindBy is > 0)
		.Select(S => $"{S.Name}  落後 {S.BehindBy} 個提交於 {S.Upstream}")
		.ToArray();

	PrintSection("分支不是 master", NotMaster);
	PrintSection("有未提交的改動", Dirty);
	PrintSection("落後於上游", Behind);
	PrintSection("讀取失敗", Failed.Select(S => $"{S.Name}  {S.Error}").ToArray());
	PrintSection("不是 git 倉庫", NotRepos.Select(S => S.Name).ToArray());

	// 一個庫可能同時命中多類問題，總結按去重後的倉庫數算。
	var Attention = Repos.Count(S => S.ChangedFileCount > 0 || S.BehindBy is > 0 || S.IsDetached || S.Branch != "master");
	if(Attention == 0){
		Echo("全部倉庫都在 master、沒有未提交改動，也沒有落後於上游。");
	}else{
		Echo($"共 {Attention} 個倉庫需要注意。");
	}
	Echo("註：落後判斷基於本地遠端追蹤引用，本次沒有執行 fetch；嵌套的獨立倉庫（gitlink）不計入未提交改動。");
}

/// 印出一個分節；沒有內容時整節略過，避免輸出大量空標題。
void PrintSection(string Title, string[] Lines){
	if(Lines.Length == 0){
		return;
	}
	Echo($"{Title} ({Lines.Length})");
	foreach(var Line in Lines){
		Echo("  " + Line);
	}
	Echo("");
}

/// 單一倉庫的檢查結果。
/// IsRepo 為 false 表示該目錄不是倉庫；Error 非空表示讀取過程出錯，其餘欄位在該情況下無意義。
record RepoState(
	string Name,
	bool IsRepo,
	string Branch,
	bool IsDetached,
	string? Upstream,
	int? BehindBy,
	int ChangedFileCount,
	string? Error);
