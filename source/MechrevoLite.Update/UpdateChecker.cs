using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace MechrevoLite.Update;

internal static class UpdateChecker
{
	internal const string DefaultBaseUrl = "https://stats.l-mechrevo.cn";

	internal const string BetaChannel = "beta";

	internal static readonly TimeSpan HttpTimeout = TimeSpan.FromSeconds(6L);

	internal static readonly TimeSpan AutoCheckInterval = TimeSpan.FromHours(6);

	internal const long MaxPackageBytes = 419430400L;

	private static readonly SemaphoreSlim Gate = new SemaphoreSlim(1, 1);

	private static UpdateInfo? cached;

	internal static Func<string, Task<string>>? HttpGetOverride { get; set; }

	internal static string? BaseUrlOverride { get; set; }

	internal static string BaseUrl => NormalizeBaseUrl(BaseUrlOverride ?? AppConfig.GetString("update_base_url") ?? "https://stats.l-mechrevo.cn");

	internal static bool AutoCheckEnabled => AppConfig.Get("check_updates", 1) != 0;

	internal static UpdateInfo? Cached => cached;
	internal static event Action<bool>? UpdateAvailabilityChanged;
	internal static bool HasAvailableUpdate => cached?.UpdateAvailable == true;

	internal static void ResetCache()
	{
		cached = null;
		AppConfig.Set("update_last_check", 0);
		AppConfig.Flush();
		UpdateAvailabilityChanged?.Invoke(false);
	}

	internal static bool ShouldAutoCheck(DateTime nowUtc, DateTime lastCheckUtc)
	{
		return nowUtc - lastCheckUtc >= AutoCheckInterval;
	}

	internal static bool ShouldAutoCheckNow(DateTime nowUtc)
	{
		return ShouldAutoCheck(nowUtc, DateTimeOffset.FromUnixTimeSeconds(AppConfig.Get("update_last_check", 0)).UtcDateTime);
	}

	internal static string BuildCheckUrl(string baseUrl, string version, string channel = "beta")
	{
		string value = NormalizeBaseUrl(baseUrl);
		return $"{value}/api/update_check.php?version={Uri.EscapeDataString(version)}&channel={Uri.EscapeDataString(channel)}";
	}

	// 上游（原作者仓库）：只做只读版本提醒，绝不下载/覆盖其二进制。
	internal const string UpstreamOwner = "LiangyuLu-lly";
	internal const string UpstreamName = "L-Mechrevo";
	/// <summary>上次合并上游时的基准版本；上游超过它才算有新版本。</summary>
	internal const string UpstreamBaseVersion = "beta23.8.7";

	// 本仓（fork）：唯一允许就地安装的更新源。
	internal const string ForkOwner = "yewyihong1117-lang";
	internal const string ForkRepo = "L-Mechrevo";
	/// <summary>本仓当前展示版本；与 fork 的 tag_name 比较决定是否可自更新。</summary>
	internal const string ForkVersion = "v1.0.0-en";

	internal const string GitHubOwner = UpstreamOwner;
	internal const string GitHubRepo = UpstreamName;
	internal static readonly string GitHubReleasesApi = "https://api.github.com/repos/" + UpstreamOwner + "/" + UpstreamName + "/releases?per_page=30";
	internal static readonly string ForkReleasesApi = "https://api.github.com/repos/" + ForkOwner + "/" + ForkRepo + "/releases?per_page=30";
	internal static readonly string ForkLatestApi = "https://api.github.com/repos/" + ForkOwner + "/" + ForkRepo + "/releases/latest";
	internal static readonly string UpstreamLatestApi = "https://api.github.com/repos/" + UpstreamOwner + "/" + UpstreamName + "/releases/latest";

	/// <summary>从 GitHub Releases 读取最新应用包（排除 GCU 服务包等非应用发布）。</summary>
	internal static async Task<UpdateInfo?> CheckSourcesAsync(bool force = false, string? versionOverride = null)
	{
		EnsureSourceConfig();
		// 配置文件里指定了自定义服务器就只用它（界面不显示，改配置文件即可）。
		string? configuredBase = AppConfig.GetString("update_base_url");
		bool hasCustomServer = !string.IsNullOrWhiteSpace(configuredBase)
			&& !string.Equals(NormalizeBaseUrl(configuredBase), DefaultBaseUrl, StringComparison.OrdinalIgnoreCase);
		if (hasCustomServer)
		{
			UpdateInfo? customInfo = await CheckAsync(force, versionOverride).ConfigureAwait(false);
			if (customInfo == null) Logger.WriteLine("自定义更新服务器检查失败，未切换到其他更新源");
			if (customInfo != null) UpdateAvailabilityChanged?.Invoke(customInfo.UpdateAvailable);
			return customInfo;
		}
		// 安装源只用本仓（fork）；上游仓库只走 CheckDualAsync 的只读提醒，绝不从这里下载二进制。
		UpdateInfo? primary = await CheckGitHubAsync(force, versionOverride).ConfigureAwait(false);
		if (primary != null) UpdateAvailabilityChanged?.Invoke(primary.UpdateAvailable);
		Logger.WriteLine("更新检查：安装源=" + (primary?.LatestVersion ?? "(无)") + " 有更新=" + (primary?.UpdateAvailable == true));
		return primary;
	}

	internal static Task<UpdateInfo?> CheckGitHubAsync(bool force = false, string? versionOverride = null)
		=> CheckGitHubReleasesAsync(ForkReleasesApi, "本仓", force, versionOverride, useCache: true);

	/// <summary>
	/// 一次点击同时检查两处：本仓（可安装）与上游（只读提醒）。
	/// 两个请求并行发出，任一失败都不影响另一处的结果。
	/// </summary>
	internal static async Task<DualUpdateResult> CheckDualAsync()
	{
		Task<UpdateInfo?> forkTask = CheckForkLatestAsync();
		Task<UpstreamReleaseInfo?> upstreamTask = CheckUpstreamLatestAsync();
		await Task.WhenAll(forkTask, upstreamTask).ConfigureAwait(continueOnCapturedContext: false);
		UpdateInfo? fork = forkTask.Status == TaskStatus.RanToCompletion ? forkTask.Result : null;
		UpstreamReleaseInfo? upstream = upstreamTask.Status == TaskStatus.RanToCompletion ? upstreamTask.Result : null;
		if (fork != null) UpdateAvailabilityChanged?.Invoke(fork.UpdateAvailable);
		Logger.WriteLine("双源检查：本仓=" + (fork?.LatestVersion ?? "(无)") + " 可更新=" + (fork?.UpdateAvailable == true)
			+ " · 上游=" + (upstream?.Tag ?? "(无新版本)") + " · 基准=" + UpstreamBaseVersion);
		return new DualUpdateResult(fork, upstream);
	}

	/// <summary>本仓 releases/latest → 可就地安装的更新信息（取 .zip 资产）。</summary>
	private static async Task<UpdateInfo?> CheckForkLatestAsync()
	{
		JObject? release = await GetLatestReleaseAsync(ForkLatestApi, "本仓").ConfigureAwait(continueOnCapturedContext: false);
		if (release == null) return null;
		string? tag = Clean(release.Value<string>("tag_name"));
		string latest = (tag ?? "").TrimStart('v', 'V');
		if (string.IsNullOrWhiteSpace(latest))
		{
			Logger.WriteLine("本仓更新检测：tag_name 为空，忽略该 Release");
			return null;
		}
		JArray? assets = release["assets"] as JArray;
		JObject? zip = assets?.OfType<JObject>().FirstOrDefault(a =>
		{
			string? name = Clean(a.Value<string>("name"));
			return name != null && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
		});
		string? fileName = Clean(zip?.Value<string>("name"));
		string? downloadUrl = Clean(zip?.Value<string>("browser_download_url"));
		long? size = zip?.Value<long?>("size");
		string? sha256 = null;
		string? digest = Clean(zip?.Value<string>("digest"));
		if (digest != null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
		{
			sha256 = digest.Substring(7);
		}
		// 没有可下载的 .zip 就不算“可更新”，避免把用户引到一个装不了的版本。
		bool newer = downloadUrl != null
			&& UpdateVersion.Compare(latest, ForkVersion.TrimStart('v', 'V')) > 0;
		return new UpdateInfo(ForkVersion, latest, "fork", false, newer,
			Clean(release.Value<string>("published_at")), Clean(release.Value<string>("body")),
			fileName, size, sha256, downloadUrl, Clean(release.Value<string>("html_url")),
			null, null, null, null, null,
			null, null, null, null);
	}

	/// <summary>上游 releases/latest → 仅当比基准版本新时返回，供界面只读展示。</summary>
	private static async Task<UpstreamReleaseInfo?> CheckUpstreamLatestAsync()
	{
		JObject? release = await GetLatestReleaseAsync(UpstreamLatestApi, "上游").ConfigureAwait(continueOnCapturedContext: false);
		if (release == null) return null;
		string? tag = Clean(release.Value<string>("tag_name"));
		if (string.IsNullOrWhiteSpace(tag))
		{
			Logger.WriteLine("上游更新检测：tag_name 为空，忽略该 Release");
			return null;
		}
		if (!IsNewerGitHub(tag, UpstreamBaseVersion))
		{
			return null;
		}
		return new UpstreamReleaseInfo(tag!,
			Clean(release.Value<string>("published_at")),
			Clean(release.Value<string>("body")),
			Clean(release.Value<string>("html_url")));
	}

	/// <summary>取单个 Release（releases/latest）。失败只记日志，返回 null。</summary>
	private static async Task<JObject?> GetLatestReleaseAsync(string apiUrl, string source)
	{
		try
		{
			using HttpRequestMessage request = new(HttpMethod.Get, apiUrl);
			request.Headers.UserAgent.ParseAdd("L-Mechrevo/" + ForkVersion);
			request.Headers.Accept.ParseAdd("application/vnd.github+json");
			using HttpResponseMessage response = await UpdateHttp.Check.SendAsync(request).ConfigureAwait(continueOnCapturedContext: false);
			response.EnsureSuccessStatusCode();
			string json = await response.Content.ReadAsStringAsync().ConfigureAwait(continueOnCapturedContext: false);
			if (JObject.Parse(json) is not JObject release)
			{
				return null;
			}
			return release;
		}
		catch (Exception ex)
		{
			Logger.WriteLine(source + "更新检测失败（静默跳过）：" + ex.GetType().Name + " " + ex.Message);
			return null;
		}
	}

	/// <summary>首次运行把主副源地址写进配置文件，之后改配置文件即可（界面不显示）。</summary>
	private static void EnsureSourceConfig()
	{
		bool changed = false;
		if (string.IsNullOrWhiteSpace(AppConfig.GetString("update_source_primary")))
		{
			AppConfig.Set("update_source_primary", "https://github.com/" + ForkOwner + "/" + ForkRepo + "/releases");
			changed = true;
		}
		if (string.IsNullOrWhiteSpace(AppConfig.GetString("update_source_secondary")))
		{
			AppConfig.Set("update_source_secondary", "https://github.com/" + ForkOwner + "/" + ForkRepo + "/releases");
			changed = true;
		}
		if (changed) AppConfig.Flush();
	}

	/// <summary>主源地址：配置文件可改，默认原项目 Releases。</summary>
	internal static string PrimaryReleasesApi
		=> ResolveReleasesApi(AppConfig.GetString("update_source_primary"), GitHubReleasesApi);

	/// <summary>副源地址：配置文件可改，默认本版仓库 Releases。</summary>
	internal static string SecondaryReleasesApi
		=> ResolveReleasesApi(AppConfig.GetString("update_source_secondary"), ForkReleasesApi);

	/// <summary>把配置文件里的仓库地址（或 API 地址）统一成 releases API。</summary>
	private static string ResolveReleasesApi(string? configured, string fallback)
	{
		if (string.IsNullOrWhiteSpace(configured)) return fallback;
		string value = configured.Trim().TrimEnd('/');
		if (value.Contains("api.github.com", StringComparison.OrdinalIgnoreCase))
		{
			return value.Contains('?', StringComparison.Ordinal) ? value : value + "?per_page=30";
		}
		int idx = value.IndexOf("github.com/", StringComparison.OrdinalIgnoreCase);
		if (idx < 0) return fallback;
		string tail = value[(idx + "github.com/".Length)..].TrimEnd('/');
		if (tail.EndsWith("/releases", StringComparison.OrdinalIgnoreCase)) tail = tail[..^"/releases".Length];
		return tail.Length == 0 ? fallback : "https://api.github.com/repos/" + tail + "/releases?per_page=30";
	}

	private static async Task<UpdateInfo?> CheckGitHubReleasesAsync(string apiUrl, string source, bool force, string? versionOverride, bool useCache)
	{
		await Gate.WaitAsync().ConfigureAwait(continueOnCapturedContext: false);
		try
		{
			if (useCache && !force && cached != null)
			{
				return cached;
			}
			if (useCache && !force && !ShouldAutoCheckNow(DateTime.UtcNow))
			{
				return cached;
			}
			string version = versionOverride ?? Program.ReleaseVersion;
			string json;
			try
			{
				using HttpRequestMessage request = new(HttpMethod.Get, apiUrl);
				request.Headers.UserAgent.ParseAdd("L-Mechrevo/" + Program.ReleaseLabel);
				request.Headers.Accept.ParseAdd("application/vnd.github+json");
				using HttpResponseMessage response = await UpdateHttp.Check.SendAsync(request).ConfigureAwait(continueOnCapturedContext: false);
				response.EnsureSuccessStatusCode();
				json = await response.Content.ReadAsStringAsync().ConfigureAwait(continueOnCapturedContext: false);
			}
			catch (Exception ex)
			{
				Logger.WriteLine(source + "更新检测失败（静默跳过）：" + ex.GetType().Name + " " + ex.Message);
				return null;
			}
			UpdateInfo? info;
			try { info = ParseGitHubReleases(json, version); }
			catch (Exception ex)
			{
				Logger.WriteLine(source + "更新检测响应无法解析（静默跳过）：" + ex.GetType().Name);
				return null;
			}
			if (info == null)
			{
				Logger.WriteLine(source + "更新检测失败：没有可用的应用 Release");
				return null;
			}
			if (useCache)
			{
				cached = info;
				AppConfig.Set("update_last_check", (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
			}
			Logger.WriteLine(source + $"更新检测：本机={info.CurrentVersion} 最新={info.LatestVersion ?? "(无)"} 有更新={info.UpdateAvailable} 资产={info.FileName ?? "(无)"}");
			return info;
		}
		finally
		{
			Gate.Release();
		}
	}

	/// <summary>取 -beta 后的发布版本号；以后主版本号可移除，不再依赖 0.293.x。</summary>
	private static string BetaVersion(string? version)
	{
		if (string.IsNullOrWhiteSpace(version)) return "";
		string text = version.Trim().TrimStart('v', 'V');
		int idx = text.IndexOf("-beta", StringComparison.OrdinalIgnoreCase);
		if (idx >= 0) return text[(idx + 5)..];
		// 以后 tag 可以只写 beta23.6.9，不再带 0.293.x 主版本。
		if (text.StartsWith("beta", StringComparison.OrdinalIgnoreCase)) return text[4..];
		return "";
	}

	private static bool IsNewerGitHub(string? candidate, string? current)
	{
		string candidateBeta = BetaVersion(candidate);
		string currentBeta = BetaVersion(current);
		// beta 包之间只看 beta 后面的版本，避免被 0.293.6.9 这类主版本号绑死。
		if (candidateBeta.Length > 0 && currentBeta.Length > 0)
		{
			return UpdateVersion.Compare(candidateBeta, currentBeta) > 0;
		}
		return UpdateVersion.Compare(candidate, current) > 0;
	}

	private static DateTime ReleasePublishedAt(JObject release)
	{
		string? text = Clean(release.Value<string>("published_at"))
			?? Clean(release.Value<string>("created_at"));
		return DateTime.TryParse(text, out DateTime value) ? value : DateTime.MinValue;
	}

	private static JObject? FindExternalGcuAsset(JArray releases)
	{
		foreach (JToken token in releases)
		{
			if (token is not JObject release) continue;
			if (release.Value<bool?>("draft") == true) continue;
			JArray? assets = release["assets"] as JArray;
			if (assets == null) continue;
			foreach (JToken assetToken in assets)
			{
				if (assetToken is not JObject asset) continue;
				string? name = Clean(asset.Value<string>("name"));
				if (name == null) continue;
				if (name.EndsWith(".7z", StringComparison.OrdinalIgnoreCase)
					&& name.Contains("gcu", StringComparison.OrdinalIgnoreCase))
				{
					return asset;
				}
			}
		}
		return null;
	}

	private static UpdateInfo? ParseGitHubReleases(string? json, string currentVersion)
	{
		if (string.IsNullOrWhiteSpace(json)) return null;
		JArray releases;
		try { releases = JArray.Parse(json); }
		catch { return null; }
		JObject? newest = null;
		string newestVersion = "";
		DateTime newestPublished = DateTime.MinValue;
		foreach (JToken token in releases)
		{
			if (token is not JObject release) continue;
			if (release.Value<bool?>("draft") == true) continue;
			string? tag = Clean(release.Value<string>("tag_name"));
			if (string.IsNullOrWhiteSpace(tag)) continue;
			string normalized = tag!.TrimStart('v', 'V');
			if (!UpdatePolicy.IsSaneVersion(normalized)) continue;
			JArray? assets = release["assets"] as JArray;
			// 更新包发布不一定附带 setup（只有 DLL 更新时也应可检测）；只要资产里
			// 有可用的 update.zip/7z 或 setup.exe 就纳入候选。
			bool hasUsableAsset = assets?.OfType<JObject>().Any(a =>
			{
				string? name = Clean(a.Value<string>("name"));
				if (name == null) return false;
				bool isUpdate = name.Contains("update", StringComparison.OrdinalIgnoreCase)
					&& (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
						|| name.EndsWith(".7z", StringComparison.OrdinalIgnoreCase));
				bool isSetup = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
					&& name.Contains("setup", StringComparison.OrdinalIgnoreCase);
				return isUpdate || isSetup;
			}) == true;
			if (!hasUsableAsset) continue;
			// 按发布时间取最新 Release，不再按版本号挑“最高版本”。
			DateTime published = ReleasePublishedAt(release);
			if (newest == null || published > newestPublished)
			{
				newest = release;
				newestVersion = normalized;
				newestPublished = published;
			}
		}
		if (newest == null) return null;
		string? chosenTag = Clean(newest.Value<string>("tag_name"));
		string latest = chosenTag?.TrimStart('v', 'V') ?? newestVersion;
		JArray? allAssets = newest["assets"] as JArray;
		JObject? updateAsset = allAssets?.OfType<JObject>().FirstOrDefault(a =>
		{
			string? name = Clean(a.Value<string>("name"));
			return name != null
				&& name.Contains("update", StringComparison.OrdinalIgnoreCase)
				&& (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
					|| name.EndsWith(".7z", StringComparison.OrdinalIgnoreCase));
		});
		JObject? setupAsset = allAssets?.OfType<JObject>().FirstOrDefault(a =>
		{
			string? name = Clean(a.Value<string>("name"));
			return name != null && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
				&& name.Contains("setup", StringComparison.OrdinalIgnoreCase);
		});
		// 优先更新包；没有更新包才回退安装包。
		JObject? chosenAsset = updateAsset ?? setupAsset;
		string? setupName = Clean(setupAsset?.Value<string>("name"));
		string? setupUrl = Clean(setupAsset?.Value<string>("browser_download_url"));
		long? setupSize = setupAsset?.Value<long?>("size");
		string? setupSha = null;
		string? setupDigest = Clean(setupAsset?.Value<string>("digest"));
		if (setupDigest != null && setupDigest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
		{
			setupSha = setupDigest.Substring(7);
		}
		string? downloadUrl = Clean(chosenAsset?.Value<string>("browser_download_url"));
		string? digest = Clean(chosenAsset?.Value<string>("digest"));
		string? sha256 = null;
		if (digest != null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
		{
			sha256 = digest.Substring(7);
		}
		long? size = chosenAsset?.Value<long?>("size");
		string? chosenName = Clean(chosenAsset?.Value<string>("name"));
		// 安装包只带安装器本身：外置 GCU 组件不再随更新走，避免多拉几十兆并拖垮更新流程。
		string? page = Clean(newest.Value<string>("html_url"));
		string? notes = Clean(newest.Value<string>("body"));
		string? date = Clean(newest.Value<string>("published_at"));
		bool available = IsNewerGitHub(latest, currentVersion);
		return new UpdateInfo(currentVersion, latest, "github", false, available, date, notes,
			chosenName, size, sha256, downloadUrl, page, null,
			null, null, null, null,
			setupName, setupUrl, setupSize, setupSha);
	}

	internal static async Task<UpdateInfo?> CheckAsync(bool force = false, string? versionOverride = null)
	{
		await Gate.WaitAsync().ConfigureAwait(continueOnCapturedContext: false);
		try
		{
			if (!force && (object)cached != null)
			{
				return cached;
			}
			if (!force && !ShouldAutoCheckNow(DateTime.UtcNow))
			{
				return cached;
			}
			string version = versionOverride ?? Program.ReleaseVersion;
			string text = BuildCheckUrl(BaseUrl, version);
			string json;
			try
			{
				string text2 = ((HttpGetOverride == null) ? (await GetCheckJsonAsync(text).ConfigureAwait(continueOnCapturedContext: false)) : (await HttpGetOverride(text).ConfigureAwait(continueOnCapturedContext: false)));
				json = text2;
			}
			catch (Exception ex)
			{
				Logger.WriteLine("更新检测失败（静默跳过）：" + ex.GetType().Name + " " + ex.Message);
				return null;
			}
			UpdateInfo updateInfo = ParseResponse(json);
			if ((object)updateInfo == null)
			{
				Logger.WriteLine("更新检测失败（静默跳过）：响应无法解析");
				return null;
			}
			updateInfo = updateInfo with
			{
				CurrentVersion = version
			};
			if (updateInfo.UpdateAvailable && !UpdateVersion.IsNewer(updateInfo.LatestVersion, updateInfo.CurrentVersion))
			{
				Logger.WriteLine($"更新检测：服务端报有更新，但 {updateInfo.LatestVersion} 并不比本机 {updateInfo.CurrentVersion} 新，按无更新处理");
				updateInfo = updateInfo with
				{
					UpdateAvailable = false
				};
			}
			cached = updateInfo;
			AppConfig.Set("update_last_check", (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
			Logger.WriteLine($"更新检测：本机={updateInfo.CurrentVersion} 服务端={updateInfo.LatestVersion ?? "(无)"} (服务端上报 current_version={updateInfo.ServerCurrentVersion ?? "(无)"}) 有更新={updateInfo.UpdateAvailable} 通道={updateInfo.Channel}{(updateInfo.ChannelFallback ? "(回退)" : "")}");
			return updateInfo;
		}
		finally
		{
			Gate.Release();
		}
	}

	private static async Task<string> GetCheckJsonAsync(string url)
	{
		using HttpResponseMessage response = await UpdateHttp.Check.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(continueOnCapturedContext: false);
		if (UpdateHttp.IsRedirect(response.StatusCode))
		{
			throw new HttpRequestException(UpdateHttp.RedirectRefusedReason(response.StatusCode));
		}
		response.EnsureSuccessStatusCode();
		return await response.Content.ReadAsStringAsync().ConfigureAwait(continueOnCapturedContext: false);
	}

	internal static string NormalizeBaseUrl(string? raw)
	{
		string text = (raw ?? "").Trim().TrimEnd('/');
		if (text.Length == 0)
		{
			return "https://stats.l-mechrevo.cn";
		}
		if (Uri.TryCreate(text, UriKind.Absolute, out Uri result) && (result.Scheme == Uri.UriSchemeHttps || (result.Scheme == Uri.UriSchemeHttp && result.IsLoopback)))
		{
			return text;
		}
		Logger.WriteLine("更新基址不合法（" + ((text.Length == 0) ? "(空)" : text) + "），已回退到默认基址 https://stats.l-mechrevo.cn");
		return "https://stats.l-mechrevo.cn";
	}

	internal static UpdateInfo? ParseResponse(string? json)
	{
		if (string.IsNullOrWhiteSpace(json))
		{
			return null;
		}
		JObject jObject;
		try
		{
			jObject = JObject.Parse(json);
		}
		catch
		{
			return null;
		}
		JToken? jToken = jObject["ok"];
		if (jToken != null && jToken.Type == JTokenType.Boolean && !jObject.Value<bool>("ok"))
		{
			return null;
		}
		if (!(jObject["data"] is JObject jObject2))
		{
			return null;
		}
		string text = Clean(jObject2.Value<string>("current_version"));
		string text2 = Clean(jObject2.Value<string>("latest_version"));
		if (text2 != null && !UpdatePolicy.IsSaneVersion(text2))
		{
			Logger.WriteLine("更新检测：服务端 latest_version 不合法（" + text2 + "），拒绝该响应");
			return null;
		}
		string text3 = Clean(jObject2.Value<string>("download_url"));
		if (text3 != null && (!Uri.TryCreate(text3, UriKind.Absolute, out Uri result) || !UpdatePolicy.IsAcceptableDownloadUri(result)))
		{
			Logger.WriteLine("更新检测：download_url 不是 HTTPS 地址（" + text3 + "），拒绝该响应");
			return null;
		}
		bool updateAvailable = jObject2.Value<bool?>("update_available") == true;
		if (text2 == null)
		{
			updateAvailable = false;
		}
		long? size = jObject2.Value<long?>("size");
		if (size.HasValue)
		{
			long valueOrDefault = size.GetValueOrDefault();
			if (!UpdatePolicy.IsAcceptablePackageSize(valueOrDefault))
			{
				Logger.WriteLine($"更新检测：size 不在允许范围（{valueOrDefault}），拒绝该响应");
				return null;
			}
		}
		return new UpdateInfo(text ?? "", text2, Clean(jObject2.Value<string>("channel")) ?? "", jObject2.Value<bool?>("channel_fallback") == true, updateAvailable, Clean(jObject2.Value<string>("release_date")), Clean(jObject2.Value<string>("notes")), Clean(jObject2.Value<string>("filename")), size, Clean(jObject2.Value<string>("sha256")), text3, Clean(jObject2.Value<string>("download_page")), text);
	}

	/// <summary>上游新版本（只读提醒用：只带展示所需字段，绝不含下载地址）。</summary>
	internal sealed record UpstreamReleaseInfo(string Tag, string? Published, string? Notes, string? Url);

	/// <summary>双源检查结果：Fork 可安装；Upstream 仅提醒。</summary>
	internal sealed record DualUpdateResult(UpdateInfo? Fork, UpstreamReleaseInfo? Upstream);

	private static string? Clean(string? value)
	{
		if (!string.IsNullOrWhiteSpace(value))
		{
			return value.Trim();
		}
		return null;
	}
}
