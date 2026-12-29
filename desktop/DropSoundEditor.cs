using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace Looted;

public partial class MainWindow
{
    private readonly DropSounds dropSounds=new();
    private readonly Dictionary<uint,string> recentGround=new();
    private Dictionary<uint,string> dropCatalog=new();
    private record DropChoice(uint Id,string Name,string File="")
    {
        public override string ToString() => $"{Name}  ({Id})"+(File.Length>0?"    •    "+Path.GetFileName(File):"");
    }
    private void DropSeen(uint id,string name,bool fresh)
    {
        if(!recentGround.ContainsKey(id) && recentGround.Count>=1000)recentGround.Remove(recentGround.Keys.First());
        recentGround[id]=name;
        if(fresh && settings.DropSounds.TryGetValue(id,out var file))dropSounds.Play(file);
    }

    private void EditDropSounds(object sender,RoutedEventArgs e)
    {
        var dialog=new Window { Owner=this,Title="Looted · Drop sounds",Width=640,Height=560,
            MinWidth=485,MinHeight=360,WindowStartupLocation=WindowStartupLocation.CenterOwner };
        var root=new DockPanel { Margin=new Thickness(16) };
        dialog.Content=root;
        void AddDocked(FrameworkElement child,Dock side)
        {
            DockPanel.SetDock(child,side);
            root.Children.Add(child);
        }
        var tabs=new ComboBox { ItemsSource=new[]{"Recently seen","Highlighted","Item database","Configured alerts"},
            SelectedIndex=0,MinWidth=180,Padding=new Thickness(6) };
        var browse=new Button { Content="Open ItemDB…",Margin=new Thickness(8,0,0,0) };
        var top=new DockPanel();
        DockPanel.SetDock(browse,Dock.Right);
        top.Children.Add(browse);top.Children.Add(tabs);
        AddDocked(top,Dock.Top);
        var search=new TextBox { Margin=new Thickness(0,10,0,8),ToolTip="Search item name or ID" };
        AddDocked(new TextBlock {Text="Search by name or item ID",Margin=new Thickness(0,10,0,0)},Dock.Top);
        AddDocked(search,Dock.Top);
        var message=new TextBlock { TextWrapping=TextWrapping.Wrap,Foreground=Brushes.LightSkyBlue,Margin=new Thickness(0,8,0,0) };
        var actions=new WrapPanel { Margin=new Thickness(0,10,0,0) };
        var choose=new Button { Content="Choose sound…" };
        var test=new Button { Content="Test" };
        var remove=new Button { Content="Remove alert" };
        foreach(var button in new[]{choose,test,remove}) {button.Margin=new Thickness(0,0,8,0);actions.Children.Add(button);}
        AddDocked(actions,Dock.Bottom);
        AddDocked(message,Dock.Bottom);
        var list=new ListBox {Padding=new Thickness(4)};
        ScrollViewer.SetHorizontalScrollBarVisibility(list,ScrollBarVisibility.Disabled);
        root.Children.Add(list);
        var recent=(monitor?.Items.Recent??[]).OrderByDescending(r=>r.LastSeen).Select(r=>new DropChoice(r.ItemId,r.Name))
            .Concat(recentGround.Reverse().Select(p=>new DropChoice(p.Key,p.Value))).DistinctBy(c=>c.Id).ToDictionary(c=>c.Id,c=>c.Name);
        string Name(uint id)
        {
            if(recent.TryGetValue(id,out var n) && !n.StartsWith("Unknown item"))return n;
            if(monitorOrigin!=null && ruleNames.TryGetValue((monitorOrigin,id),out var known))return known;
            return dropCatalog.GetValueOrDefault(id,settings.DropNames.GetValueOrDefault(id,"Unknown item"));
        }
        void Selected()
        {
            var item=list.SelectedItem as DropChoice;
            choose.IsEnabled=item!=null;
            test.IsEnabled=remove.IsEnabled=item?.File.Length>0;
            message.Text=item==null?"Select an item to assign a sound. Alerts apply across all characters.":
                item.File.Length==0?"No sound assigned":item.File;
        }
        void Filter(uint? select=null)
        {
            IEnumerable<uint> ids=tabs.SelectedIndex switch {
                1=>settings.HighlightedItemIds,2=>dropCatalog.Keys,3=>settings.DropSounds.Keys,_=>recent.Keys};
            string q=search.Text.Trim();
            var results=ids.Where(id=>q.Length==0 || id.ToString().Contains(q) || Name(id).Contains(q,StringComparison.OrdinalIgnoreCase))
                .Select(id=>new DropChoice(id,Name(id),settings.DropSounds.GetValueOrDefault(id,"")));
            var choices=(tabs.SelectedIndex==0?results:results.OrderBy(c=>c.Name,StringComparer.OrdinalIgnoreCase)).ToArray();
            list.ItemsSource=choices;
            list.SelectedItem=choices.FirstOrDefault(c=>c.Id==select);
            if(list.SelectedItem!=null)list.ScrollIntoView(list.SelectedItem);
            Selected();
            if(choices.Length==0)message.Text=tabs.SelectedIndex==2 && dropCatalog.Count==0?
                "Open ItemDB.xml to search it and its adjacent item files.":"No matching items.";
        }
        void SaveRules(DropChoice item,string? file)
        {
            var old=settings.DropSounds;var labels=settings.DropNames;
            settings.DropSounds=new(old);settings.DropNames=new(labels);
            if(file==null){settings.DropSounds.Remove(item.Id);settings.DropNames.Remove(item.Id);}
            else {settings.DropSounds[item.Id]=file;settings.DropNames[item.Id]=item.Name;}
            if(!Save()){settings.DropSounds=old;settings.DropNames=labels;message.Text=SaveStatus.Text;return;}
            Filter(item.Id);
        }
        choose.Click+=(_,_)=>{
            if(list.SelectedItem is not DropChoice item)return;
            var picker=new OpenFileDialog{Title="Choose sound for "+item.Name,Filter="Sound files|*.wav;*.mp3;*.wma;*.m4a"};
            if(picker.ShowDialog(dialog)==true)SaveRules(item,picker.FileName);
        };
        test.Click+=(_,_)=>{if(list.SelectedItem is DropChoice item)dropSounds.Play(item.File);};
        remove.Click+=(_,_)=>{if(list.SelectedItem is DropChoice item)SaveRules(item,null);};
        list.SelectionChanged+=(_,_)=>Selected();
        search.TextChanged+=(_,_)=>Filter();
        async Task LoadDb(string path,bool save)
        {
            browse.IsEnabled=false;
            message.Text="Reading item database…";
            try
            {
                var loaded=await Task.Run(()=>DropCatalog.Read(path));
                if(!dialog.IsVisible)return;
                dropCatalog=loaded;
                if(save){settings.DropDatabase=path;Save();}
                Filter();
            }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or System.Xml.XmlException or InvalidDataException or ArgumentException)
            {message.Text=ex.Message;}
            finally{browse.IsEnabled=true;}
        }
        browse.Click+=async (_,_)=>{
            var picker=new OpenFileDialog{Title="Open an extracted ItemDB XML file",Filter="Item database|ItemDB*.xml|XML files|*.xml"};
            if(picker.ShowDialog(dialog)!=true)return;
            browse.IsEnabled=false;tabs.SelectedIndex=2;search.Clear();
            await LoadDb(picker.FileName,true);
        };
        tabs.SelectionChanged+=async (_,_)=>{
            search.Clear();Filter();
            if(tabs.SelectedIndex!=2 || !browse.IsEnabled || dropCatalog.Count>0)return;
            var path=settings.DropDatabase;
            if(string.IsNullOrEmpty(path))
                for(var dir=new DirectoryInfo(AppContext.BaseDirectory);dir!=null;dir=dir.Parent)
                {
                    path=Path.Combine(dir.FullName,"MabiModding","NewestPatchData","data","db","ItemDB.xml");
                    if(File.Exists(path))break;
                }
            if(File.Exists(path))await LoadDb(path!,false);
        };
        var error=dropSounds.Error;
        dropSounds.Error=text=>message.Text=text;
        dialog.Closed+=(_,_)=>dropSounds.Error=error;
        Filter();
        dialog.ShowDialog();
    }
}
