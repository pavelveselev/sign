namespace Invest.Sign.Router.Core.Model;

/// <summary>
/// Фаза жизненного цикла этапа. Набор закрыт и одинаков для всех этапов; какой именно этап выполняется,
/// говорит <see cref="StageInstance.StageKey"/>. Новый вид этапа не требует нового значения.
/// </summary>
public enum StageState
{
    /// <summary>Вход в этап выполнен, обработчик ещё не отработал успешно.</summary>
    Pending,

    /// <summary>Этап ожидания: обработчик вызван, событие ещё не наступило.</summary>
    Waiting,

    Done,
    Rejected,
    Expired,
    Failed,
}

public static class StageStateExtensions
{
    public static bool IsTerminal(this StageState state) =>
        state is not (StageState.Pending or StageState.Waiting);

    /// <summary>Значение, хранимое в <c>SGN_STAGE_INSTANCE.state</c>.</summary>
    public static string ToCode(this StageState state) => state switch
    {
        StageState.Pending => "PENDING",
        StageState.Waiting => "WAITING",
        StageState.Done => "DONE",
        StageState.Rejected => "REJECTED",
        StageState.Expired => "EXPIRED",
        StageState.Failed => "FAILED",
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, null),
    };

    public static StageState ParseStageState(string code) => code switch
    {
        "PENDING" => StageState.Pending,
        "WAITING" => StageState.Waiting,
        "DONE" => StageState.Done,
        "REJECTED" => StageState.Rejected,
        "EXPIRED" => StageState.Expired,
        "FAILED" => StageState.Failed,
        _ => throw new ArgumentOutOfRangeException(nameof(code), code, "Unknown stage state."),
    };
}
