using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using PodBridge.Services;
namespace PodBridge.Tests;
public static class ReleaseCases
{
    public static void Run(Action<bool,string> check)
    {
        var data=new byte[]{1,2,3};
        string name="PodBridge-1.1.0-Setup-x64.exe";
        var json=JsonSerializer.Serialize(new {draft=false,prerelease=false,tag_name="v1.1.0",assets=new[]{
            new {name,size=3,digest="sha256:"+Convert.ToHexString(SHA256.HashData(data)),
                browser_download_url="https://github.com/ZhangShiwei-222/PodBridge/releases/download/v1.1.0/"+name}}});
        var digest=Convert.ToHexString(SHA256.HashData(data));
        check(ReleaseUpdate.InstallerHash(digest+"  "+name,name)==digest,"public manifest match");
        bool mismatch=false;
        try{ReleaseUpdate.InstallerHash(digest+"  unexpected.exe",name);}catch(InvalidDataException){mismatch=true;}
        check(mismatch,"public manifest wrong asset rejected");
        var current=new Version(1,0,0);
        var update=ReleaseUpdate.Parse(json,current)!;
        check(update.Version==new Version(1,1,0),"update version");
        check(ReleaseUpdate.Parse(json,update.Version)==null && ReleaseUpdate.Parse(json,new Version(2,0,0))==null,"reject downgrade");
        check(ReleaseUpdate.Parse(json.Replace("false","true"),current)==null,"skip draft");
        bool rejected=false;
        try{ReleaseUpdate.Parse(json.Replace("github.com","example.org"),current);}catch(InvalidDataException){rejected=true;}
        check(rejected,"reject off-repo file");
        update.VerifyAsync(new MemoryStream(data),default).GetAwaiter().GetResult();
        data[0]=0;
        rejected=false;
        try{update.VerifyAsync(new MemoryStream(data),default).GetAwaiter().GetResult();}catch(InvalidDataException){rejected=true;}
        check(rejected,"tampering stops update");
    }
}
