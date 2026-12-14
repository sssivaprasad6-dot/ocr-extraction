using System.IO.Compression;

// Usage: dotnet run --project tools/MakeZip -- <sourceDir> <out.zip>
if (args.Length != 2) { Console.Error.WriteLine("usage: MakeZip <sourceDir> <out.zip>"); return 2; }
var src = Path.GetFullPath(args[0]);
var outZip = Path.GetFullPath(args[1]);
Directory.CreateDirectory(Path.GetDirectoryName(outZip)!);
if (File.Exists(outZip)) File.Delete(outZip);

var files = Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal).ToList();
using (var fs = new FileStream(outZip, FileMode.CreateNew)) // seekable stream: sizes go in the headers, no data descriptors
using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
{
    foreach (var f in files)
    {
        var name = Path.GetRelativePath(src, f).Replace(Path.DirectorySeparatorChar, '/');
        zip.CreateEntryFromFile(f, name, CompressionLevel.Optimal);
    }
}
Console.WriteLine($"{outZip}: {files.Count} files, {new FileInfo(outZip).Length:N0} bytes");
return 0;
