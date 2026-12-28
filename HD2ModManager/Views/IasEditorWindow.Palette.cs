using System.Windows;
using System.Windows.Controls;
using HD2SourceMigration.IasConversion;
using HD2SourceModel;
using HD2ModCore.Localization;

namespace HD2ModManager.Views;

internal sealed partial class IasEditorWindow
{
    // The editor writes existing albedo resources. Expose shared use before a slider can change one.
    internal sealed class MaterialPalette
    {
        private sealed record Choice(int Number, ulong ColorId, string Label)
        {
            public override string ToString() => Label;
        }
        private readonly ComboBox choices = new() { DisplayMemberPath=nameof(Choice.Label) };
        private readonly StackPanel controls = new() { IsEnabled=false };
        private readonly TextBlock hint = new() { TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,5,0,6) };
        private readonly Slider temperature,tint,saturation,brightness;
        private readonly Dictionary<ulong,MaterialColor> colors = [];
        private IReadOnlyDictionary<ulong,MaterialColor> saved = new Dictionary<ulong,MaterialColor>();
        private bool loading;
        public Expander Section { get; } = new() { Header=L.T("局部调色"), IsEnabled=false, Margin=new Thickness(0,6,0,6) };
        public event Action? Changed;
        public bool IsChanged => saved.Count!=colors.Count || colors.Any(p=>saved.GetValueOrDefault(p.Key)!=p.Value);
        public Dictionary<ulong,MaterialColor> Snapshot() => new(colors);

        public MaterialPalette(Func<string,double,double,StackPanel,Slider> parameter)
        {
            var panel=new StackPanel { Margin=new Thickness(0,6,0,0) };
            Section.Content=panel;
            panel.Children.Add(IasChoiceSearch.Wrap(choices, L.T("搜索调色材质或槽位")));
            panel.Children.Add(hint);
            panel.Children.Add(controls);
            temperature=parameter(L.T("色温 · 冷 → 暖"),-1,1,controls);
            tint=parameter(L.T("色调 · 绿 → 洋红"),-1,1,controls);
            saturation=parameter(L.T("局部饱和度"),0,2,controls);
            brightness=parameter(L.T("局部亮度"),0,2,controls);
            var reset=new Button { Content=L.T("清除此底图调色") };
            controls.Children.Add(reset);
            reset.Click+=(_,_)=> { SetValues(MaterialColor.Neutral); Apply(); };
            choices.SelectionChanged+=(_,_)=>Select();
            foreach (var slider in new[]{temperature,tint,saturation,brightness})
                slider.ValueChanged+=(_,_)=>Apply();
            Select();
        }

        public void Restore(IReadOnlyDictionary<ulong,MaterialColor> values)
        {
            saved=values;
            colors.Clear();
            foreach (var (id,color) in values) colors.Add(id,color);
            Select();
        }

        public void ResetAll()
        {
            colors.Clear();
            Select();
            Changed?.Invoke();
        }

        public void Load(IEnumerable<(int Number,ulong MaterialId,uint Slot)> slots, IReadOnlyDictionary<ulong,IasPreviewTexture> maps)
        {
            choices.SelectedIndex=-1;
            var items=new List<Choice>();
            var uses=maps.Values.GroupBy(m=>m.ColorId).ToDictionary(g=>g.Key,g=>g.Count());
            foreach (var (number,id,slot) in slots)
                if (maps.TryGetValue(id,out var map) && map.Editable)
                {
                    string suffix=uses[map.ColorId]>1 ? L.F($" · {uses[map.ColorId]} 个材质共用") : "";
                    items.Add(new(number,map.ColorId,L.F($"材质 {number} · {slot:x8}{suffix}")));
                }
            choices.ItemsSource=items;
            Section.IsEnabled=items.Count>0;
            if (items.Count==0) Section.IsExpanded=false;
            Select();
        }

        public void Pick(int number)
        {
            choices.SelectedItem=choices.Items.Cast<Choice>().FirstOrDefault(c=>c.Number==number);
            if (choices.SelectedIndex<0) hint.Text=L.T("此材质没有可编辑的本地底图。");
        }

        private void Select()
        {
            Section.Header=colors.Count==0 ? L.T("局部调色") : L.F($"局部调色 · 已调整 {colors.Count} 张底图");
            var choice=choices.SelectedItem as Choice;
            controls.IsEnabled=choice!=null;
            hint.Text=choice==null ? L.T("从列表选择材质，或左键点击模型。") : L.T("共用此底图的部件和其他外观会同步变化。");
            SetValues(choice==null ? MaterialColor.Neutral : colors.GetValueOrDefault(choice.ColorId,MaterialColor.Neutral));
        }

        private void SetValues(MaterialColor value)
        {
            loading=true;
            temperature.Value=value.Temperature;
            tint.Value=value.Tint;
            saturation.Value=value.Saturation;
            brightness.Value=value.Brightness;
            loading=false;
        }

        private void Apply()
        {
            if (loading || choices.SelectedItem is not Choice choice) return;
            var color=new MaterialColor((float)temperature.Value,(float)tint.Value,(float)saturation.Value,(float)brightness.Value);
            if (color==MaterialColor.Neutral) colors.Remove(choice.ColorId);
            else colors[choice.ColorId]=color;
            Section.Header=colors.Count==0 ? L.T("局部调色") : L.F($"局部调色 · 已调整 {colors.Count} 张底图");
            Changed?.Invoke();
        }
    }
}
