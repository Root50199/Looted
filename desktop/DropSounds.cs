using System.IO;
using System.Xml;
using System.Windows.Media;

namespace Looted;

public sealed class DropSounds : IDisposable
{
    private readonly Dictionary<string,MediaPlayer> players = new(StringComparer.OrdinalIgnoreCase);
    public Action<string>? Error;
    public void Play(string file)
    {
        try
        {
            if (!File.Exists(file)) { Error?.Invoke("Missing drop sound: " + file); return; }
            if (!players.TryGetValue(file,out var player))
            {
                player = new MediaPlayer { Volume = 1 };
                player.MediaFailed += (_,_) =>
                {
                    players.Remove(file);
                    player.Close();
                    Error?.Invoke("Could not play " + Path.GetFileName(file));
                };
                player.Open(new Uri(Path.GetFullPath(file)));
                players[file] = player;
            }
            player.Position = TimeSpan.Zero;
            player.Play();
        }
        catch(Exception ex) when(ex is IOException or ArgumentException or InvalidOperationException or NotSupportedException)
        { Error?.Invoke(ex.Message); }
    }
    public void Dispose()
    {
        foreach(var player in players.Values)player.Close();
        players.Clear();
    }
}

public static class DropCatalog
{
    public static Dictionary<uint,string> Read(string path)
    {
        var folder=Path.GetDirectoryName(path)!;
        var files=new List<string>{path};
        if(Path.GetFileName(path).Equals("ItemDB.xml",StringComparison.OrdinalIgnoreCase))
            foreach(var suffix in new[]{"ETC","MainEquip","SubEquip","Weapon","Script"})
            {
                var sibling=Path.Combine(folder,$"ItemDB_{suffix}.xml");
                if(File.Exists(sibling))files.Add(sibling);
            }
        var items=new Dictionary<uint,string>();
        foreach(var file in files)
        {
            var stem=Path.GetFileNameWithoutExtension(file);
            var labels=Path.Combine(folder,"..","local","xml",stem+".english.txt");
            var names=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            if(File.Exists(labels))
                foreach(var line in File.ReadLines(labels))
                {
                    int i=line.IndexOf('\t');
                    if(i>0)names[$"_LT[xml.{stem}.{line[..i]}]"]=line[(i+1)..].Trim();
                }
            using var reader=XmlReader.Create(file,new XmlReaderSettings {DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null});
            while(reader.Read())
            {
                if(reader.NodeType!=XmlNodeType.Element || reader.LocalName!="Mabi_Item" ||
                    !uint.TryParse(reader.GetAttribute("ID"),out var id) || id==0)continue;
                string name=reader.GetAttribute("Text_Name1")??"";
                if(name.StartsWith("_LT["))name=names.GetValueOrDefault(name,"");
                if(string.IsNullOrWhiteSpace(name))name=reader.GetAttribute("Text_Name0")??"";
                items[id]=string.IsNullOrWhiteSpace(name)?$"Unknown item {id}":name.Trim();
            }
        }
        if(items.Count==0)throw new InvalidDataException("No Mabi_Item entries found. Choose an extracted ItemDB XML file.");
        return items;
    }
}
