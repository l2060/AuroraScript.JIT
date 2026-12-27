using System;
using System.ComponentModel.Design;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using EnvDTE;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Task = System.Threading.Tasks.Task;

namespace AuroraScript.VisualStudio;

[PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
[ProvideMenuResource("Menus.ctmenu", 1)]
[Guid("8DDDA5BB-5F76-4291-B687-514DDD55E6AD")]
public sealed class NativeDeclarationsPackage : AsyncPackage
{
    private const int Generate = 0x0100, ChooseFolder = 0x0101, Open = 0x0102, AutoGenerate = 0x0103;
    private const string DirectoryProperty = "AuroraNativeDeclarationDirectory";
    private const string AutoProperty = "AuroraAutoGenerate";
    private const uint ProjectFile = (uint)_PersistStorageType.PST_PROJECT_FILE;

    private DTE _dte = null!;
    private IVsSolution _solution = null!;
    private bool _busy;

    protected override async Task InitializeAsync(CancellationToken cancellationToken, IProgress<ServiceProgressData> progress)
    {
        await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
        var commands = await GetServiceAsync(typeof(IMenuCommandService)) as IMenuCommandService
            ?? throw new InvalidOperationException("Visual Studio menu service unavailable.");
        _dte = await GetServiceAsync(typeof(SDTE)) as DTE
            ?? throw new InvalidOperationException("Visual Studio automation service unavailable.");
        _solution = await GetServiceAsync(typeof(SVsSolution)) as IVsSolution
            ?? throw new InvalidOperationException("Visual Studio solution service unavailable.");
        var group = new Guid("92D69088-154E-4A84-BA57-CE3F66E7C154");
        foreach (int id in new[] { Generate, ChooseFolder, Open, AutoGenerate })
        {
            var command = new OleMenuCommand((_, _) => { _ = JoinableTaskFactory.RunAsync(() => ExecuteAsync(id)); },
                new CommandID(group, id));
            command.BeforeQueryStatus += (_, _) =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                var selection = SelectedProject();
                command.Visible = selection != null;
                command.Enabled = selection != null && !_busy &&
                    _dte.Solution.SolutionBuild.BuildState != vsBuildState.vsBuildStateInProgress;
                if (id == AutoGenerate)
                    command.Checked = selection != null && IsAutomatic(selection.Value.Properties);
            };
            commands.AddCommand(command);
        }
    }

    private (Project Project, IVsBuildPropertyStorage Properties)? SelectedProject()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var items = _dte.SelectedItems;
        if (items.Count != 1 || items.Item(1).Project is not { } project ||
            !project.FullName.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ||
            ErrorHandler.Failed(_solution.GetProjectOfUniqueName(project.UniqueName, out var hierarchy)) ||
            hierarchy is not IVsBuildPropertyStorage storage) return null;
        return (project, storage);
    }

    private static string? Read(IVsBuildPropertyStorage storage, string name)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return ErrorHandler.Succeeded(storage.GetPropertyValue(name, null, ProjectFile, out var value)) ? value : null;
    }

    private static bool IsAutomatic(IVsBuildPropertyStorage storage)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return string.Equals(Read(storage, AutoProperty), "true", StringComparison.OrdinalIgnoreCase);
    }

    private async Task ExecuteAsync(int id)
    {
        await JoinableTaskFactory.SwitchToMainThreadAsync(DisposalToken);
        if (_busy || SelectedProject() is not { } selection) return;
        _busy = true;
        try
        {
            var (project, storage) = selection;
            var projectFile = project.FullName;
            var root = Path.GetDirectoryName(projectFile) + Path.DirectorySeparatorChar;
            var setting = Read(storage, DirectoryProperty);
            var directory = Path.GetFullPath(Path.Combine(root, string.IsNullOrWhiteSpace(setting) ? "Scripts" : setting));
            var file = Path.Combine(directory, "native.global.as");

            switch (id)
            {
                case ChooseFolder:
                    using (var dialog = new FolderBrowserDialog
                    {
                        Description = "Choose the directory for native.global.as",
                        SelectedPath = Directory.Exists(directory) ? directory : root
                    })
                    {
                        if (dialog.ShowDialog() != DialogResult.OK) return;
                        var path = dialog.SelectedPath;
                        if (path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) path = path.Substring(root.Length);
                        if (string.Equals(path.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) path = ".";
                        ErrorHandler.ThrowOnFailure(storage.SetPropertyValue(DirectoryProperty, null, ProjectFile, path));
                        project.Save();
                    }
                    break;
                case AutoGenerate:
                    ErrorHandler.ThrowOnFailure(storage.SetPropertyValue(AutoProperty, null, ProjectFile,
                        IsAutomatic(storage) ? "false" : "true"));
                    project.Save();
                    break;
                case Open:
                    if (!File.Exists(file)) throw new FileNotFoundException($"Generate the declaration file first.\n{file}");
                    _dte.ItemOperations.OpenFile(file);
                    break;
                case Generate:
                    if (!project.Saved) project.Save();
                    var configuration = project.ConfigurationManager.ActiveConfiguration.ConfigurationName;
                    bool overwrite = false;
                    while (true)
                    {
                        foreach (Document document in _dte.Documents)
                            if (!document.Saved && (file.Equals(document.FullName, StringComparison.OrdinalIgnoreCase) ||
                                (document.FullName.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) &&
                                 document.ProjectItem?.ContainingProject?.UniqueName == project.UniqueName)))
                                throw new InvalidOperationException($"Save or discard changes in {document.FullName} before generating.");
                        _dte.StatusBar.Text = "Generating AuroraScript declarations...";
                        var result = await Task.Run(() => RunTargetAsync(projectFile, configuration, overwrite));
                        await JoinableTaskFactory.SwitchToMainThreadAsync(DisposalToken);
                        if (result.Success)
                        {
                            _dte.StatusBar.Text = "AuroraScript generated " + file;
                            break;
                        }
                        _dte.StatusBar.Text = "AuroraScript declarations were not generated.";
                        if (overwrite || !result.Log.Contains("error AURORADECL002:"))
                            throw new InvalidOperationException(result.Log.Contains("MSB4057")
                                ? "Reference a version of AuroraScript.JIT that includes the AuroraGenerateNativeDeclarations target.\n" + result.Log
                                : result.Log);
                        if (VsShellUtilities.ShowMessageBox(this, $"This file contains manual changes.\n{file}\nReplace it with generated declarations?",
                            "AuroraScript", OLEMSGICON.OLEMSGICON_WARNING, OLEMSGBUTTON.OLEMSGBUTTON_YESNO,
                            OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_SECOND) != (int)DialogResult.Yes) return;
                        overwrite = true;
                    }
                    break;
            }
        }
        catch (Exception ex)
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync(DisposalToken);
            VsShellUtilities.ShowMessageBox(this, ex.Message, "AuroraScript", OLEMSGICON.OLEMSGICON_CRITICAL,
                OLEMSGBUTTON.OLEMSGBUTTON_OK, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
        }
        finally { _busy = false; }
    }

    private static async Task<(bool Success, string Log)> RunTargetAsync(string project, string configuration, bool overwrite)
    {
        if (configuration.IndexOfAny(new[] { '"', ';', ',', '\\' }) >= 0)
            throw new ArgumentException("Unsupported build configuration " + configuration);
        var dotnet = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe");
        using var process = System.Diagnostics.Process.Start(new ProcessStartInfo
        {
            FileName = dotnet,
            WorkingDirectory = Path.GetDirectoryName(project),
            Arguments = $"msbuild \"{project}\" -restore -t:AuroraGenerateNativeDeclarations -nologo -v:minimal " +
                        $"\"-p:Configuration={configuration}\" -p:AuroraOverwrite={overwrite}",
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        });
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await Task.WhenAll(output, error).ConfigureAwait(false);
        process.WaitForExit();
        return (process.ExitCode == 0, (await output) + (await error));
    }
}
