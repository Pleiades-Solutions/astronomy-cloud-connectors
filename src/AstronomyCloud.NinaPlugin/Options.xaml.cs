using System.ComponentModel.Composition;
using System.Windows;

namespace AstronomyCloud.NinaPlugin;

[Export(typeof(ResourceDictionary))]
public partial class Options : ResourceDictionary
{
    public Options()
    {
        InitializeComponent();
    }
}
