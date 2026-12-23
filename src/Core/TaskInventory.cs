using System.Runtime.InteropServices;
using System.Xml;
using System.Xml.Linq;

namespace Afterglow.Core;

internal sealed record JobResult(HashSet<string> Signatures, Dictionary<string,string> Exes, bool Complete);

internal static class TaskInventory
{
    private static void Release(object? item)
    {
        if (item != null && Marshal.IsComObject(item)) Marshal.ReleaseComObject(item);
    }

    internal static JobResult Read()
    {
        var hashes = new HashSet<string>(StringComparer.Ordinal);
        var files = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        bool complete = true;
        int folders = 0;
        void Scan(dynamic folder, int depth)
        {
            if (depth > 6 || ++folders > 96 || hashes.Count >= 512) { complete = false; return; }
            dynamic? tasks = null, sub = null;
            try
            {
                string path = (string)folder.Path;
                if (path.Equals(@"\Microsoft", StringComparison.OrdinalIgnoreCase)) return;
                tasks = folder.GetTasks(1);
                int count = (int)tasks.Count;
                for (int i=1;i<=count;i++)
                {
                    if (hashes.Count >= 512) {complete=false;break;}
                    dynamic? t = null;
                    try
                    {
                        t = tasks[i];
                        string name=(string)t.Name;
                        string xml=(string)t.Xml;
                        if (xml.Length > 524288) {complete=false;continue;}
                        using var reader=XmlReader.Create(new StringReader(xml),new XmlReaderSettings{
                            XmlResolver=null,DtdProcessing=DtdProcessing.Prohibit,MaxCharactersInDocument=524288});
                        var doc=XDocument.Load(reader);
                        var command=doc.Descendants().FirstOrDefault(e=>e.Name.LocalName=="Command" && e.Parent?.Name.LocalName=="Exec")?.Value;
                        string file=AppIdentity.ExtractExe(command);
                        string key=path.TrimEnd('\\')+"\\"+name;
                        hashes.Add(AppIdentity.Key(key+"|"+file+"|"+(bool)t.Enabled));
                        if (file.Length>0) files[key]=file;
                    }
                    catch(Exception e) when (e is COMException or UnauthorizedAccessException or XmlException || AppIdentity.Missing(e)) { complete=false; }
                    finally { Release((object?)t); }
                }
                sub=folder.GetFolders(0);
                int total=(int)sub.Count;
                for (int i=1;i<=total;i++)
                {
                    if (folders >= 96 || hashes.Count >= 512) {complete=false;break;}
                    dynamic? child=null;
                    try { child=sub[i]; Scan(child,depth+1); }
                    catch(Exception e) when (e is COMException || AppIdentity.Missing(e)) {complete=false;}
                    finally { Release((object?)child); }
                }
            }
            finally { Release((object?)tasks); Release((object?)sub); }
        }

        dynamic? service=null,root=null;
        try
        {
            Type? type=Type.GetTypeFromProgID("Schedule.Service");
            if (type==null) return new(hashes,files,false);
            service=Activator.CreateInstance(type);
            if (service==null) return new(hashes,files,false);
            service.Connect();
            root=service.GetFolder(@"\");
            Scan(root,0);
        }
        catch (Exception e) when (e is COMException or InvalidOperationException ||
            AppIdentity.Missing(e) || e is Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { complete=false; }
        finally { Release((object?)root); Release((object?)service); }
        return new(hashes,files,complete);
    }
}
