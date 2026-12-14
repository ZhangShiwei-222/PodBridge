using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace PodBridge.Services;

public sealed record ReleaseUpdate(Version Version, Uri Download, string Sha256, long Size)
{
    private const string Repository = "ZhangShiwei-222/PodBridge";
    private static readonly HttpClient Client = new() { Timeout=TimeSpan.FromMinutes(5), MaxResponseContentBufferSize=1024*1024 };
    static ReleaseUpdate() { Client.DefaultRequestHeaders.UserAgent.ParseAdd("PodBridge/" + typeof(ReleaseUpdate).Assembly.GetName().Version!.ToString(3)); }
    public static ReleaseUpdate? Parse(string json, Version current)
    {
        using var document=JsonDocument.Parse(json);
        var release=document.RootElement;
        if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean()) return null;
        string? tag=release.GetProperty("tag_name").GetString();
        if (tag is not { Length: > 1 } || tag[0]!='v' || !Version.TryParse(tag[1..],out var next) || tag!="v"+next
            || next.Build<0 || next.Revision>=0 || next<=current) return null;
        string name=$"PodBridge-{next}-Setup-x64.exe";
        string url=$"https://github.com/{Repository}/releases/download/{tag}/{name}";
        foreach(var item in release.GetProperty("assets").EnumerateArray())
        {
            if (item.GetProperty("name").GetString()!=name || item.GetProperty("browser_download_url").GetString()!=url) continue;
            var hash=item.GetProperty("digest").GetString();
            long size=item.GetProperty("size").GetInt64();
            if (hash?.Length==71 && hash.StartsWith("sha256:",StringComparison.Ordinal) && hash[7..].All(Uri.IsHexDigit)
                && size is >0 and <268435456) return new(next,new Uri(url),hash[7..],size);
        }
        throw new InvalidDataException("新版安装包或校验信息暂不可用。");
    }
    public static async Task<ReleaseUpdate?> LatestAsync(CancellationToken token)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var current=typeof(ReleaseUpdate).Assembly.GetName().Version!;
        try
        {
            string json=await Client.GetStringAsync($"https://api.github.com/repos/{Repository}/releases/latest",deadline.Token);
            return Parse(json,current);
        }
        catch(HttpRequestException)
        {
            return await LatestPublicAsync(current,deadline.Token);
        }
    }
    public static async Task<ReleaseUpdate?> LatestPublicAsync(Version current,CancellationToken token)
    {
        string root=$"https://github.com/{Repository}/releases";
        using var page=await Client.GetAsync(root+"/latest",HttpCompletionOption.ResponseHeadersRead,token);
        page.EnsureSuccessStatusCode();
        string? url=page.RequestMessage?.RequestUri?.GetLeftPart(UriPartial.Path);
        string prefix=root+"/tag/v";
        if (url==null || !url.StartsWith(prefix,StringComparison.Ordinal)
            || !Version.TryParse(url[prefix.Length..],out var next) || next.Build<0 || next.Revision>=0 || url!=prefix+next)
            throw new InvalidDataException();
        if (next<=current) return null;
        string location=root+"/download/v"+next+"/";
        string sums=await Client.GetStringAsync(location+$"SHA256SUMS-{next}.txt",token);
        string file=$"PodBridge-{next}-Setup-x64.exe";
        string hash=InstallerHash(sums,file);
        using var request=new HttpRequestMessage(HttpMethod.Head,location+file);
        using var result=await Client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,token);
        result.EnsureSuccessStatusCode();
        if (result.Content.Headers.ContentLength is not long length || length is <=0 or >=268435456)
            throw new InvalidDataException();
        return new(next,new Uri(location+file),hash,length);
    }
    public static string InstallerHash(string manifest,string name)
    {
        foreach(string line in manifest.Split((char)10))
        {
            var parts=line.Trim().Split(' ',StringSplitOptions.RemoveEmptyEntries);
            if(parts.Length==2 && parts[1]==name && parts[0].Length==64 && parts[0].All(Uri.IsHexDigit))
                return parts[0];
        }
        throw new InvalidDataException("未找到安装包的 SHA-256。");
    }
    public async Task VerifyAsync(Stream content, CancellationToken token)
    {
        if (content.Length!=Size || !Convert.ToHexString(await SHA256.HashDataAsync(content,token)).Equals(Sha256,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("安装包校验失败，未运行。");
    }
    public async Task<string> FetchAsync(CancellationToken token)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        var ct=deadline.Token;
        var folder=Path.Combine(SettingsStore.DataDirectory,"updates",Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var path=Path.Combine(folder,"PodBridge-Setup.exe");
        using var response=await Client.GetAsync(Download,HttpCompletionOption.ResponseHeadersRead,ct);
        response.EnsureSuccessStatusCode();
        if(response.RequestMessage?.RequestUri?.Scheme!="https") throw new InvalidDataException();
        await using var input=await response.Content.ReadAsStreamAsync(ct);
        await using var output=new FileStream(path+".part",FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,81920,true);
        byte[] data=new byte[81920];
        int count;
        while((count=await input.ReadAsync(data,ct))>0)
        {
            if(output.Position+count>Size) throw new InvalidDataException();
            await output.WriteAsync(data.AsMemory(0,count),ct);
        }
        output.Position=0;
        await VerifyAsync(output,ct);
        await output.DisposeAsync();
        File.Move(path+".part",path);
        return path;
    }
}
