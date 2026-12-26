using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
static class Headless
{
    public static AssemblyLoadContext Load()
    {
        var data = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "sts2.dll"));
        // 下列替身限于已核对版本，且只在独立测试进程的内存中生效。
        // 不写回程序集。保留原版规则、奖励、卡牌、遗物和随机数实现。
        if (Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)) != "395DC11003EA6ABED934D9CE13CEC62C151715B30399A0D7805978A4E3BDBBF0")
            throw new NotSupportedException("This test fixture is pinned to the reviewed sts2.dll v0.115.0 (5b7e59a8).");
        using var pe = new PEReader(new MemoryStream(data));
        var md = pe.GetMetadataReader();
        foreach (var h in md.TypeDefinitions)
        {
            var d = md.GetTypeDefinition(h);
            var type = md.GetString(d.Namespace) + "." + md.GetString(d.Name);
            foreach (var mm in d.GetMethods())
            {
                var m = md.GetMethodDefinition(mm);
                var key = type + "." + md.GetString(m.Name);
                byte[]? body = key switch
                {
                    "MegaCrit.Sts2.Core.Logging.Logger.GetIsRunningFromGodotEditor" => [0x16, 0x2a],
                    "MegaCrit.Sts2.Core.ControllerInput.MegaInput..cctor" => [0x2a],
                    "MegaCrit.Sts2.Core.Logging.ConsoleLogPrinter.Print" => [0x2a],
                    _ => null
                };
                if (body is null) continue;
                var rva = m.RelativeVirtualAddress;
                var sec = pe.PEHeaders.SectionHeaders.First(s => rva >= s.VirtualAddress && rva < s.VirtualAddress + s.VirtualSize);
                var pos = rva - sec.VirtualAddress + sec.PointerToRawData;
                data[pos] = (byte)(2 + 4 * body.Length); body.CopyTo(data, pos + 1);
                Console.WriteLine("test stub: " + key);
            }
        }
        var alc = new AssemblyLoadContext("offline");
        alc.LoadFromStream(new MemoryStream(data));
        foreach (var dep in Directory.GetFiles(AppContext.BaseDirectory, "STS2-RitsuLib*.dll")) alc.LoadFromAssemblyPath(dep);
        return alc;
    }
}




