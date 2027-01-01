using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using Fishy.Processing.Api;
using Fishy.Processing.Implementation;
using Microsoft.Win32;

namespace Fishy_Deobfuscator.UI;

public partial class MainWindow : Window
{
    private string? _selectedFilePath;

    public MainWindow() => InitializeComponent();

    private void BrowseButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = ".NET assemblies (*.dll;*.exe)|*.dll;*.exe|All files (*.*)|*.*", Title = "Select a managed .NET assembly" };
        if (dialog.ShowDialog(this) == true)
            SetSelectedFile(dialog.FileName);
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files)
            SetSelectedFile(files[0]);
    }

    private void SetSelectedFile(string filePath)
    {
        _selectedFilePath = filePath;
        FilePathTextBox.Text = filePath;
        DeobfuscateButton.IsEnabled = true;
        StatusText.Text = "Ready";
    }

    private async void DeobfuscateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedFilePath is null || !File.Exists(_selectedFilePath))
        {
            MessageBox.Show(this, "Select an existing assembly file first.", "No input assembly", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var inputPath = _selectedFilePath;
        var arguments = BuildTransformArguments(inputPath);
        if (arguments.Count == 1)
        {
            MessageBox.Show(this, "Select at least one deobfuscation stage.", "No stages selected", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!TransformCommandLine.TryParse(arguments.ToArray(), "deobfuscator", defaultVerbose: false, out var command, out var parseError))
        {
            MessageBox.Show(this, parseError, "Could not configure deobfuscation", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        var stages = command.CreateStages();

        SetBusy(true);
        ActivityList.Items.Clear();
        try
        {
            var result = await Task.Run(() => ProcessAssembly(inputPath, stages, ReportProgress));
            StatusText.Text = $"Completed · {result.Changes} change(s)";
            StatusText.Foreground = (Brush)FindResource("Brush.Accent");
            ActivityList.Items.Add($"Saved: {result.OutputPath}");
            MessageBox.Show(this, $"Deobfuscation completed.\n\nOutput: {result.OutputPath}\nChanges: {result.Changes}", "Completed", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception exception)
        {
            StatusText.Text = "Failed";
            StatusText.Foreground = Brushes.IndianRed;
            ActivityList.Items.Add($"Error: {exception.Message}");
            MessageBox.Show(this, exception.Message, "Deobfuscation failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private static (string OutputPath, int Changes) ProcessAssembly(string inputPath, IReadOnlyList<ITransform> stages, Action<string> progress)
    {
        var fullInputPath = Path.GetFullPath(inputPath);
        var outputPath = Path.Combine(Path.GetDirectoryName(fullInputPath)!, Path.GetFileNameWithoutExtension(fullInputPath) + ".Fishy" + Path.GetExtension(fullInputPath));
        using var module = ModuleProcessor.Load(fullInputPath);
        var context = new ProcessingContext(module, fullInputPath, outputPath, progress);
        foreach (var stage in stages)
            context.Stages.Add(stage);

        var changes = ModuleProcessor.Run(context, progress);
        return (outputPath, changes);
    }

    private void ReportProgress(string message)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (message.Contains(": processed ", StringComparison.Ordinal))
                StatusText.Text = message;
            else
                ActivityList.Items.Add(message);
        });
    }

    private void SetBusy(bool busy)
    {
        DeobfuscateButton.IsEnabled = !busy;
        BusyProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        StatusText.Text = busy ? "Processing..." : StatusText.Text;
        if (busy)
            StatusText.Foreground = (Brush)FindResource("Brush.Text.Secondary");
    }

    private List<string> BuildTransformArguments(string inputPath)
    {
        var arguments = new List<string> { inputPath };
        if (CalliCheckBox.IsChecked == true)
            arguments.Add("--armdot-calli");
        if (ControlFlowCheckBox.IsChecked == true)
            arguments.Add("--control-flow");
        if (VirtualizationCheckBox.IsChecked == true)
            arguments.Add("--virtualize");
        if (StringsCheckBox.IsChecked == true)
            arguments.Add("--armdot-strings");
        if (DemoLimitCheckBox.IsChecked == true)
            arguments.Add("--armdot-demo-limit");
        if (InliningCheckBox.IsChecked == true)
            arguments.Add("--armdot-inline");
        if (CleanupCheckBox.IsChecked == true)
            arguments.Add("--armdot-cleanup");
        return arguments;
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        CalliCheckBox.IsChecked = true;
        ControlFlowCheckBox.IsChecked = true;
        VirtualizationCheckBox.IsChecked = true;
        StringsCheckBox.IsChecked = true;
        DemoLimitCheckBox.IsChecked = true;
        InliningCheckBox.IsChecked = true;
        CleanupCheckBox.IsChecked = true;
    }

    private void DeselectAll_Click(object sender, RoutedEventArgs e)
    {
        CalliCheckBox.IsChecked = false;
        ControlFlowCheckBox.IsChecked = false;
        VirtualizationCheckBox.IsChecked = false;
        StringsCheckBox.IsChecked = false;
        DemoLimitCheckBox.IsChecked = false;
        InliningCheckBox.IsChecked = false;
        CleanupCheckBox.IsChecked = false;
    }
}
