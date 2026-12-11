using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EMCLDesktop.Services;

namespace EMCLDesktop.ViewModels;

public partial class MainViewModel
{
    [RelayCommand]
    private void SetHdlcRetryPreset()
    {
        HdlcRetryEditor.Load(
        [
            new(HdlcRetryAction.SendReceiveReady),
            new(HdlcRetryAction.RepeatUnacknowledgedInformationFrame, OnlyAfterPreviousTimeout: true)
        ]);
        HdlcInformationFrameRetryCount = Math.Max(HdlcInformationFrameRetryCount, 2);
    }
}

public sealed partial class HdlcRetryEditorViewModel : ViewModelBase
{
    private readonly ObservableCollection<HdlcRetryStepViewModel> steps = [];

    public HdlcRetryEditorViewModel() => Steps = new(steps);

    public ReadOnlyObservableCollection<HdlcRetryStepViewModel> Steps { get; }
    [ObservableProperty] public partial bool IsEnabled { get; set; }

    partial void OnIsEnabledChanged(bool value)
    {
        if (value && steps.Count == 0) AddStep();
    }

    [RelayCommand]
    private void AddStep()
    {
        steps.Add(new(new HdlcRetryStep(HdlcRetryAction.SendReceiveReady)));
        UpdatePositions();
    }

    [RelayCommand]
    private void RemoveStep(HdlcRetryStepViewModel step)
    {
        if (steps.Remove(step)) UpdatePositions();
    }

    [RelayCommand]
    private void MoveStepUp(HdlcRetryStepViewModel step) => MoveStep(step, -1);

    [RelayCommand]
    private void MoveStepDown(HdlcRetryStepViewModel step) => MoveStep(step, 1);

    private void MoveStep(HdlcRetryStepViewModel step, int offset)
    {
        int index = steps.IndexOf(step);
        int destination = index + offset;
        if (index < 0 || destination < 0 || destination >= steps.Count) return;
        steps.Move(index, destination);
        UpdatePositions();
    }

    private void UpdatePositions()
    {
        for (int i = 0; i < steps.Count; i++)
            steps[i].SetPosition(i, steps.Count);
    }

    internal void Load(IReadOnlyList<HdlcRetryStep>? sequence)
    {
        steps.Clear();
        if (sequence is not null)
            foreach (var step in sequence)
                steps.Add(new(step));
        UpdatePositions();
        IsEnabled = sequence is not null;
    }

    internal HdlcRetryStep[]? Capture() => IsEnabled ? steps.Select(step => step.Capture()).ToArray() : null;
}

public sealed partial class HdlcRetryStepViewModel : ViewModelBase
{
    private static readonly IReadOnlyList<HdlcRetryActionOption> ActionOptions =
    [
        new(HdlcRetryAction.SendReceiveReady, "Отправить RR"),
        new(HdlcRetryAction.RepeatUnacknowledgedInformationFrame, "Повторить неподтверждённый I-кадр"),
        new(HdlcRetryAction.RepeatLastFrame, "Повторить последний отправленный кадр"),
        new(HdlcRetryAction.UseDefault, "Стандартное действие EMCL"),
        new(HdlcRetryAction.Stop, "Завершить обмен с ошибкой")
    ];

    internal HdlcRetryStepViewModel(HdlcRetryStep step)
    {
        SelectedAction = ActionOptions.First(option => option.Action == step.Action);
        OnlyAfterPreviousTimeout = step.OnlyAfterPreviousTimeout;
    }

    public IReadOnlyList<HdlcRetryActionOption> Actions => ActionOptions;
    [ObservableProperty] public partial HdlcRetryActionOption SelectedAction { get; set; }
    [ObservableProperty] public partial bool OnlyAfterPreviousTimeout { get; set; }
    [ObservableProperty] public partial bool CanMoveUp { get; private set; }
    [ObservableProperty] public partial bool CanMoveDown { get; private set; }

    internal void SetPosition(int index, int count)
    {
        CanMoveUp = index > 0;
        CanMoveDown = index < count - 1;
        if (index == 0) OnlyAfterPreviousTimeout = false;
    }

    internal HdlcRetryStep Capture() => new(SelectedAction.Action, OnlyAfterPreviousTimeout);
}

public sealed record HdlcRetryActionOption(HdlcRetryAction Action, string Name);
