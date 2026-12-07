using AutomationException = Novalist.Sdk.Automation.AutomationException;
using Novalist.Sdk.Hooks;
using Novalist.Sdk.Models;
using Novalist.Sdk.Models.Wizards;
using Novalist.Sdk.Services;
using Xunit;

namespace Novalist.Sdk.Tests.Services;

public sealed class HostAutomationTests
{
    [Fact]
    public void HostWithoutAutomationReturnsNoService()
    {
        IHostServices host = new HostWithoutAutomation();

        Assert.Null(host.Automation);
    }

    [Fact]
    public void AutomationExceptionPreservesTheClientMessage()
    {
        var error = new AutomationException("Open a draft before sharing.");

        Assert.Equal("Open a draft before sharing.", error.Message);
    }

    // Leave Automation unimplemented to exercise the SDK's default interface member.
    private sealed class HostWithoutAutomation : IHostServices
    {
        public IExtensionFileService FileService => throw new NotSupportedException();
        public IExtensionProjectService ProjectService => throw new NotSupportedException();
        public IExtensionEntityService EntityService => throw new NotSupportedException();
        public IExtensionResearchService ResearchService => throw new NotSupportedException();
        public IExtensionReviewService ReviewService => throw new NotSupportedException();
        public IExtensionStoryService StoryService => throw new NotSupportedException();
        public IExtensionArchiveService ArchiveService => throw new NotSupportedException();
        public string HostVersion => throw new NotSupportedException();
        public string CurrentLanguage => throw new NotSupportedException();
        public string WritingLanguage => throw new NotSupportedException();
        public string CurrentLanguageDisplayName => throw new NotSupportedException();

        public event Action<ProjectInfo>? ProjectLoaded { add => throw new NotSupportedException(); remove => throw new NotSupportedException(); }
        public event Action<SceneInfo>? SceneOpened { add => throw new NotSupportedException(); remove => throw new NotSupportedException(); }
        public event Action<SceneInfo>? SceneSaved { add => throw new NotSupportedException(); remove => throw new NotSupportedException(); }
        public event Action<BookInfo>? BookChanged { add => throw new NotSupportedException(); remove => throw new NotSupportedException(); }
        public event Action<string>? LanguageChanged { add => throw new NotSupportedException(); remove => throw new NotSupportedException(); }

        public string GetExtensionDataPath(string extensionId) => throw new NotSupportedException();
        public string GetExtensionSettingsPath(string extensionId) => throw new NotSupportedException();
        public void PostToUI(Action action) => throw new NotSupportedException();
        public IExtensionLocalization GetLocalization(string extensionId) => throw new NotSupportedException();
        public void ShowNotification(string message) => throw new NotSupportedException();
        public Task<string?> PickFolderAsync(string title) => throw new NotSupportedException();
        public Task<string?> PickFileAsync(string title, bool images = false) => throw new NotSupportedException();
        public IBusyProgress ShowBusyProgress(BusyProgressOptions options) => throw new NotSupportedException();
        public void ActivateContentView(string viewKey) => throw new NotSupportedException();
        public void ToggleRightSidebar(string panelId) => throw new NotSupportedException();
        public void RegisterEditorExtension(IEditorExtension extension) => throw new NotSupportedException();
        public void UnregisterEditorExtension(IEditorExtension extension) => throw new NotSupportedException();
        public void RegisterInlineActionContributor(IInlineActionContributor contributor) => throw new NotSupportedException();
        public void UnregisterInlineActionContributor(IInlineActionContributor contributor) => throw new NotSupportedException();
        public IReadOnlyList<IInlineActionContributor> GetInlineActionContributors() => throw new NotSupportedException();
        public Task<WizardResult?> RunWizardAsync(WizardDefinition definition, WizardResult? seed = null) => throw new NotSupportedException();
        public void RegisterHotkey(HotkeyDescriptor descriptor) => throw new NotSupportedException();
        public void UnregisterHotkey(string actionId) => throw new NotSupportedException();
        public Task<SceneAnalysisRecord?> GetSceneAnalysisAsync(string sceneId) => throw new NotSupportedException();
        public Task SaveSceneAnalysisAsync(SceneAnalysisRecord record, string sceneText) => throw new NotSupportedException();
        public Task<bool> IsSceneAnalysisStaleAsync(string sceneId, string sceneText) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> GetStaleSceneIdsAsync(IReadOnlyList<SceneTextPair> scenes) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> GetConfirmedMentionIdsAsync(string chapterGuid, string sceneId) => throw new NotSupportedException();
        public IReadOnlyList<IAiHook> GetAiHooks() => throw new NotSupportedException();
        public IReadOnlyList<HostCommandInfo> GetCommands() => throw new NotSupportedException();
        public Task<bool> InvokeCommandAsync(string commandId, string? argumentsJson = null) => throw new NotSupportedException();
        public void RegisterCommand(HostCommandInfo command, Func<string?, Task> handler) => throw new NotSupportedException();
        public void UnregisterCommand(string commandId) => throw new NotSupportedException();
        public void RegisterExportPostProcessor(IExportPostProcessor processor) => throw new NotSupportedException();
        public void UnregisterExportPostProcessor(IExportPostProcessor processor) => throw new NotSupportedException();
        public string? ReadHostData(string key) => throw new NotSupportedException();
        public Task WriteHostDataAsync(string key, string json) => throw new NotSupportedException();
    }
}
