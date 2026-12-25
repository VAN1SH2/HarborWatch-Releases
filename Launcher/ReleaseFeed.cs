using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HarborWatchLauncher;

internal sealed record GameVersion(int Major, int Minor, int Patch, string Pre) : IComparable<GameVersion>
{
    static readonly Regex Pattern = new(@"^v?(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?$", RegexOptions.CultureInvariant);
    public static bool TryParse(string? s, out GameVersion version)
    {
        version = null!;
        if (s is null || s.Length > 90) return false;
        var m = Pattern.Match(s);
        if (!m.Success || !int.TryParse(m.Groups[1].Value, out var a) || !int.TryParse(m.Groups[2].Value, out var b) || !int.TryParse(m.Groups[3].Value, out var c)) return false;
        string pre = m.Groups[4].Value;
        if (pre.Split('.').Any(x => x.Length > 1 && x.All(char.IsAsciiDigit) && x[0]=='0')) return false;
        version = new(a,b,c,pre);
        return true;
    }
    public override string ToString() => $"{Major}.{Minor}.{Patch}" + (Pre.Length == 0 ? "" : "-" + Pre);
    public int CompareTo(GameVersion? other)
    {
        if (other is null) return 1;
        int r = Major.CompareTo(other.Major); if (r != 0) return r;
        r = Minor.CompareTo(other.Minor); if (r != 0) return r;
        r = Patch.CompareTo(other.Patch); if (r != 0) return r;
        if (Pre.Length == 0 || other.Pre.Length == 0) return (Pre.Length == 0).CompareTo(other.Pre.Length == 0);
        string[] x = Pre.Split('.'), y = other.Pre.Split('.');
        for(int i=0;i<Math.Min(x.Length,y.Length);i++)
        {
            bool xn=x[i].All(char.IsAsciiDigit), yn=y[i].All(char.IsAsciiDigit);
            if(xn && yn) r=x[i].Length.CompareTo(y[i].Length) is var len && len!=0 ? len : string.CompareOrdinal(x[i],y[i]);
            else if(xn != yn) r=xn ? -1 : 1;
            else r=string.CompareOrdinal(x[i],y[i]);
            if(r!=0) return r;
        }
        return x.Length.CompareTo(y.Length);
    }
}
internal sealed record Package(GameVersion Version, Uri Url, long Size, string Digest, Uri? ChecksumUrl, string AssetName);
internal sealed record TransferProgress(string Stage, long Done = 0, long Total = 0);
internal sealed class ReleaseFeed : IDisposable
{
    const string Repo = "VAN1SH2/HarborWatch-Releases";
    const string Api = "https://api.github.com/repos/" + Repo + "/releases";
    public const long MaxArchive = 2L * 1024 * 1024 * 1024;
    readonly HttpClient http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(10) };
    public ReleaseFeed() { http.DefaultRequestHeaders.UserAgent.ParseAdd("HarborWatchLauncher/1.0.2"); }
    static bool Allowed(Uri u) => u.Scheme == "https" && u.IsDefaultPort && u.UserInfo.Length==0 &&
        (u.Host.Equals("api.github.com",StringComparison.OrdinalIgnoreCase) || u.Host.Equals("github.com",StringComparison.OrdinalIgnoreCase) ||
        u.Host.Equals("release-assets.githubusercontent.com",StringComparison.OrdinalIgnoreCase) || u.Host.Equals("objects.githubusercontent.com",StringComparison.OrdinalIgnoreCase));
    async Task<HttpResponseMessage> GetAsync(Uri uri, CancellationToken ct)
    {
        for(int i=0;i<6;i++)
        {
            if (!Allowed(uri)) throw new InvalidDataException("Ссылка ведёт не на официальный HTTPS-сервер GitHub.");
            var res=await http.GetAsync(uri,HttpCompletionOption.ResponseHeadersRead,ct);
            if ((int)res.StatusCode is 301 or 302 or 303 or 307 or 308)
            {
                var loc=res.Headers.Location; res.Dispose();
                if(loc is null) throw new HttpRequestException("GitHub вернул некорректное перенаправление.");
                uri=loc.IsAbsoluteUri ? loc : new Uri(uri,loc); continue;
            }
            if (!res.IsSuccessStatusCode)
            {
                int status=(int)res.StatusCode;res.Dispose();
                throw new HttpRequestException($"GitHub: HTTP {status}. Попробуйте позже.");
            }
            return res;
        }
        throw new HttpRequestException("Слишком много перенаправлений.");
    }
    static string Prop(JsonElement e,string p) => e.TryGetProperty(p,out var v)&&v.ValueKind==JsonValueKind.String ? v.GetString()! : "";
    static bool True(JsonElement e,string p) => e.TryGetProperty(p,out var v)&&v.ValueKind==JsonValueKind.True;
    static Uri AssetUri(JsonElement asset,string tag,string name)
    {
        var expected=new Uri("https://github.com/"+Repo+"/releases/download/"+Uri.EscapeDataString(tag)+"/"+Uri.EscapeDataString(name));
        if(!Uri.TryCreate(Prop(asset,"browser_download_url"),UriKind.Absolute,out var actual) ||
            !string.Equals(expected.AbsoluteUri,actual.AbsoluteUri,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Некорректный адрес файла релиза.");
        return expected;
    }
    static string Digest(JsonElement asset)
    {
        string digest=Prop(asset,"digest");
        return digest.StartsWith("sha256:",StringComparison.OrdinalIgnoreCase)&&ValidHash(digest[7..]) ? digest[7..].ToLowerInvariant() : "";
    }
    internal static bool ValidHash(string? s) => s is not null && s.Length==64 && s.All(Uri.IsHexDigit);
    internal static IEnumerable<Package> ParseReleases(JsonElement releases)
    {
        foreach(var rel in releases.EnumerateArray())
        {
            string tag=Prop(rel,"tag_name");
            if(True(rel,"draft") || !GameVersion.TryParse(tag,out var version) || !rel.TryGetProperty("assets",out var a)) continue;
            string name=$"HarborWatch-{version}-Windows-x64.zip";
            var assets=a.EnumerateArray().ToArray();
            var matches=assets.Where(v=>Prop(v,"name")==name && Prop(v,"state")=="uploaded").ToArray();
            if(matches.Length!=1) continue;
            var zip=matches[0];
            if(!zip.TryGetProperty("size",out var sizeP)||!sizeP.TryGetInt64(out long size)||size<=0||size>MaxArchive) continue;
            var sums=assets.Where(v=>Prop(v,"name")==name+".sha256" && Prop(v,"state")=="uploaded").ToArray();
            string digest=Digest(zip);
            if(digest.Length==0 && sums.Length!=1) continue;
            Uri? sum=sums.Length==1 ? AssetUri(sums[0],tag,name+".sha256") : null;
            yield return new(version,AssetUri(zip,tag,name),size,digest,sum,name);
        }
    }
    public async Task<Package> LatestAsync(CancellationToken ct)
    {
        List<Package> matches=[];
        for(int page=1;page<=10;page++)
        {
            using var res=await GetAsync(new Uri(Api+$"?per_page=100&page={page}"),ct);
            using var stream=await res.Content.ReadAsStreamAsync(ct);
            using var doc=await JsonDocument.ParseAsync(stream,cancellationToken:ct);
            matches.AddRange(ParseReleases(doc.RootElement));
            if(doc.RootElement.GetArrayLength()<100) break;
            if(page==10) throw new InvalidDataException("Не удалось полностью проверить список версий.");
        }
        var best=matches.OrderByDescending(x=>x.Version).FirstOrDefault();
        return best ?? throw new InvalidDataException("В GitHub Releases пока нет подходящей сборки Windows x64.");
    }
    public async Task<string> ExpectedHashAsync(Package pkg,CancellationToken ct)
    {
        // GitHub attaches a digest to the actual zip asset. A separate checksum is used when the digest is unavailable.
        if(ValidHash(pkg.Digest)) return pkg.Digest;
        if(pkg.ChecksumUrl is null) throw new InvalidDataException("У сборки отсутствует SHA-256.");
        using var res=await GetAsync(pkg.ChecksumUrl,ct);
        using var input=await res.Content.ReadAsStreamAsync(ct);
        byte[] bytes=new byte[4097];
        int total=0,n;
        while(total<bytes.Length&&(n=await input.ReadAsync(bytes.AsMemory(total),ct))>0) total+=n;
        if(total==bytes.Length) throw new InvalidDataException("Файл SHA-256 слишком велик.");
        string txt=System.Text.Encoding.UTF8.GetString(bytes,0,total).Trim();
        var m=Regex.Match(txt,@"^([a-fA-F0-9]{64})[ \t]+\*?([^\r\n]+)$");
        if(!m.Success || !string.Equals(m.Groups[2].Value,pkg.AssetName,StringComparison.Ordinal)) throw new InvalidDataException("SHA-256 не соответствует файлу релиза.");
        return m.Groups[1].Value.ToLowerInvariant();
    }
    public async Task DownloadAsync(Package pkg,string path,IProgress<TransferProgress> progress,CancellationToken ct)
    {
        using var res=await GetAsync(pkg.Url,ct);
        if(res.Content.Headers.ContentLength is long len && len!=pkg.Size) throw new InvalidDataException("Размер сборки отличается от данных GitHub.");
        await using var input=await res.Content.ReadAsStreamAsync(ct);
        await using var output=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None,131072,true);
        byte[] data=new byte[131072];long total=0,last=0;
        while(true)
        {
            int n=await input.ReadAsync(data,ct);if(n==0)break;
            total+=n;if(total>pkg.Size||total>MaxArchive)throw new InvalidDataException("Получено слишком много данных.");
            await output.WriteAsync(data.AsMemory(0,n),ct);
            if(total-last>=256*1024){progress.Report(new("Загрузка",total,pkg.Size));last=total;}
        }
        if(total!=pkg.Size)throw new InvalidDataException("Загрузка прервана: неполный файл.");
        await output.FlushAsync(ct);progress.Report(new("Загрузка",total,pkg.Size));
    }
    public void Dispose()=>http.Dispose();
}