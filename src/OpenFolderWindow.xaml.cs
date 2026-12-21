using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace MyIDE;

public partial class OpenFolderWindow : Window
{
    public OpenFolderWindow()
    {
        InitializeComponent();
        TypePicker.Items.Add(new ComboBoxItem { Content = "파이썬", Tag = FolderProjectType.Python });
        TypePicker.Items.Add(new ComboBoxItem { Content = "Go", Tag = FolderProjectType.Go });
        TypePicker.Items.Add(new ComboBoxItem { Content = "Git 저장소", Tag = FolderProjectType.Git });
        TypePicker.SelectedIndex = 0;
        DpiChanged += (_, _) => InvalidateMeasure();
        Loaded += (_, _) => FolderPath.Focus();
    }

    // Set once the dialog is accepted.
    public string? Directory { get; private set; }

    internal FolderProjectType ProjectType => (FolderProjectType)((ComboBoxItem)TypePicker.SelectedItem).Tag;

    private void Browse(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "프로젝트 디렉터리 선택" };
        if (System.IO.Directory.Exists(FolderPath.Text.Trim()))
            dialog.InitialDirectory = FolderPath.Text.Trim();
        if (dialog.ShowDialog(this) == true)
            FolderPath.Text = dialog.FolderName;
    }

    private void FolderChanged(object sender, TextChangedEventArgs e) =>
        OpenButton.IsEnabled = FolderPath.Text.Trim().Length > 0;

    private void Accept(object sender, RoutedEventArgs e)
    {
        var path = FolderPath.Text.Trim().Trim('"');
        if (!Path.IsPathFullyQualified(path) || !System.IO.Directory.Exists(path))
        {
            MessageBox.Show(this, "디렉터리를 찾을 수 없습니다. 전체 경로를 입력하거나 \"찾아보기…\"로 선택하세요.", Title,
                MessageBoxButton.OK, MessageBoxImage.Warning);
            FolderPath.Focus();
            return;
        }
        Directory = path;
        DialogResult = true;
    }
}
