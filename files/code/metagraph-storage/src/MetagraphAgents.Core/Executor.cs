using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using MetagraphAgents.Net;
using MetagraphAgents.Rules;
using MetagraphStorage;
using Polly;
using Polly.Retry;

namespace MetagraphAgents;

public static class RunStatus
{
    public const string Succeeded = "Succeeded", Rejected = "Rejected", Failed = "Failed", TimedOut = "TimedOut",
        Retracted = "Retracted", AwaitingApproval = "AwaitingApproval",
        /// <summary>Писатель временно недоступен: активация осталась в повестке и будет повторена.</summary>
        Deferred = "Deferred";
}

public sealed class RuleEngineOptions
{
    /// <summary>Предел каскада «событие → активация → ChangeSet → событие» (раздел 12.9).</summary>
    public int MaxCascadeDepth { get; init; } = 10;
    /// <summary>Таймаут одной записи; через CancellationToken и Polly (раздел 12.7).</summary>
    public TimeSpan ActivationTimeout { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>Быстрые повторы записи внутри одной попытки (писатель занят или переподключается).</summary>
    public int WriteRetries { get; init; } = 5;
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromMilliseconds(100);
    /// <summary>Если быстрые повторы не помогли, активация остаётся в повестке и повторяется с растущей паузой:
    /// от DeferDelay до MaxDeferDelay. Временный отказ писателя активацию не теряет.</summary>
    public TimeSpan DeferDelay { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaxDeferDelay { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>Сколько раз повторять активацию, отклонённую предусловиями (данные изменились между чтением и записью).</summary>
    public int MaxPreconditionRetries { get; init; } = 3;
    /// <summary>Системные элементы (с системным атрибутом kind) агент напрямую менять не может — только через proposal (12.8).</summary>
    public bool ProtectSystemElements { get; init; } = true;
    /// <summary>Записывать структуру альфа-сети в метаграф фрагментом (kind=alpha_network / alpha_node / alpha_memory).</summary>
    public bool ProjectAlphaNetwork { get; init; } = true;
}

public enum ExecOutcome
{
    /// <summary>Исполнение завершено (успехом или окончательным отказом).</summary>
    Done,
    /// <summary>Активация возвращена в повестку и будет исполнена ещё раз.</summary>
    Requeued,
}

/// <summary>Абстракция исполнителя: сейчас — последовательное исполнение в цикле среды, позже — акторы (Akka.NET), раздел 12.6.</summary>
public interface IActivationExecutor
{
    Task<ExecOutcome> ExecuteAsync(Activation activation, CancellationToken ct = default);
}

/// <summary>Исполнитель активаций (раздел 12.7): подставляет переменные в консеквент по рабочей памяти, собирает
/// ChangeSet с предусловиями и отправляет его единственному писателю. Временные отказы писателя активацию не теряют.</summary>
public sealed class ActivationExecutor : IActivationExecutor
{
    private readonly WorkingMemory _wm;
    private readonly IChangeSetSink _writer;
    private readonly AgentStateStore _state;
    private readonly Agenda _agenda;
    private readonly RuleEngineOptions _opt;
    private readonly ResiliencePipeline _pipeline;

    public ActivationExecutor(WorkingMemory wm, IChangeSetSink writer, AgentStateStore state, Agenda agenda, RuleEngineOptions opt)
    {
        (_wm, _writer, _state, _agenda, _opt) = (wm, writer, state, agenda, opt);
        _pipeline = new ResiliencePipelineBuilder()
            .AddTimeout(opt.ActivationTimeout)
            .AddRetry(new RetryStrategyOptions
            {
                ShouldHandle = new PredicateBuilder().Handle<WriterBusyException>().Handle<WriterUnavailableException>(),
                MaxRetryAttempts = opt.WriteRetries, Delay = opt.RetryDelay, BackoffType = DelayBackoffType.Exponential,
            }).Build();
    }

    public async Task<ExecOutcome> ExecuteAsync(Activation a, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var depth = a.TriggerDepth + 1;
        Guid? csId = null;
        long? resultSeq = null;
        string status;
        string? state = "fired", error = null;      // state = null — запись рефракции не трогаем
        var outcome = ExecOutcome.Done;
        var record = true;
        try
        {
            if (!_agenda.IsLive(a.RuleId, a.Key)) { status = RunStatus.Retracted; state = null; goto done; } // совпадение пропало до исполнения
            if (a.Rule.Agent.Mode == AgentDef.Proposal) { status = RunStatus.AwaitingApproval; error = "режим proposal пока не реализован (шаг 7 плана)"; goto done; }
            if (depth > _opt.MaxCascadeDepth) { status = RunStatus.Failed; state = "failed"; error = $"cascade_depth {depth} > {_opt.MaxCascadeDepth}"; goto done; }

            var cs = BuildChangeSet(_wm, a, depth, _opt.ProtectSystemElements);
            csId = cs.ChangeSetId;
            // WaitAsync: писатель не принимает токен, а таймаут должен сработать, даже если он завис.
            // Повтор безопасен: changeset_id детерминированный, уже применённый ChangeSet второй раз не запишется.
            var res = await _pipeline.ExecuteAsync(async t => await _writer.SubmitAsync(cs).WaitAsync(t), ct);
            resultSeq = res.CommitSeq;
            status = RunStatus.Succeeded;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _agenda.Requeue(a);                         // остановка среды: активация остаётся pending и исполнится после старта
            throw;
        }
        catch (PreconditionFailedException e)
        {
            // Данные изменились между чтением рабочей памяти и записью (12.7 п.5). Активация возвращается в повестку:
            // цикл среды сначала применит новые события (совпадение может при этом пропасть), потом повторит.
            status = RunStatus.Rejected; error = e.Message;
            if (a.Attempt < _opt.MaxPreconditionRetries && _agenda.Requeue(a with { Attempt = a.Attempt + 1 }))
            {
                outcome = ExecOutcome.Requeued; state = null; error += " (повтор после пересопоставления)";
            }
        }
        catch (ChangeSetRejectedException e) { status = RunStatus.Rejected; error = e.Message; }
        catch (Exception e) when (e is WriterBusyException or WriterUnavailableException or Polly.Timeout.TimeoutRejectedException)
        {
            // Временный отказ: писатель занят, переподключается или не ответил за таймаут. Активация не теряется.
            var delay = TimeSpan.FromTicks(Math.Min(_opt.MaxDeferDelay.Ticks, _opt.DeferDelay.Ticks << Math.Min(a.Deferrals, 16)));
            error = $"{e.Message} (повтор через {delay.TotalSeconds:0.#} с)";
            state = null;
            if (_agenda.Requeue(a with { Deferrals = a.Deferrals + 1, NotBefore = DateTime.UtcNow + delay }))
            {
                status = RunStatus.Deferred; outcome = ExecOutcome.Requeued;
                record = a.Deferrals == 0;              // в журнал — только первый отказ, чтобы простой писателя его не забил
            }
            else status = RunStatus.Retracted;
        }
        catch (Exception e) { status = RunStatus.Failed; state = "failed"; error = e.Message; }
        done:
        sw.Stop();
        if (state is not null) await _state.SetStateAsync(a.RuleId, a.Key, state);
        if (record) await _state.RecordRunAsync(a.RuleId, a.Key, a.TriggerSeq, status, csId, resultSeq, error, depth, sw.Elapsed.TotalMilliseconds);
        return outcome;
    }

    /// <summary>Детерминированный id: повтор той же активации даёт тот же changeset_id и не пишет дважды (7.3, 12.7).</summary>
    public static Guid ChangeSetIdFor(string ruleId, string key, long triggerSeq)
    {
        var h = SHA256.HashData(Encoding.UTF8.GetBytes($"{ruleId}|{key}|{triggerSeq}"));
        return new Guid(h.AsSpan(0, 16));
    }

    /// <summary>Собрать ChangeSet по текущей рабочей памяти. Предусловия («связанные элементы не отключены»,
    /// «прочитанное не изменилось») закрывают окно между рабочей памятью и записью.</summary>
    internal static ChangeSet BuildChangeSet(WorkingMemory memory, Activation a, int depth,
        bool protectSystemElements, bool attachCreatedToScope = true)
    {
        var vars = a.Match.Vars;
        ElementInfo Elem(string v) => memory.Get(vars[v]) ?? throw new InvalidOperationException($"элемент {vars[v]} не найден в рабочей памяти");

        var preconditions = new List<Precondition>();
        foreach (var id in vars.Values.Distinct()) preconditions.Add(new Exists(id));     // связанные элементы не отключены
        var read = new HashSet<(string, string)>();

        string Ref(string? v) => v is null ? throw new RuleException("нет ссылки") : vars.TryGetValue(v, out var id) ? id : Alias(v);
        static string Alias(string v) => "$" + v.TrimStart('?');

        Value Eval(Expr e)
        {
            if (e.IsLiteral) return e.Literal!;
            if (e.Attr is null) return Value.Ref(Ref(e.Var));
            if (!vars.ContainsKey(e.Var!)) throw new RuleException($"атрибут {e.Var}.{e.Attr}: переменная создаётся этим же правилом");
            var v = Elem(e.Var!).Get(e.Attr) ?? Value.Null;
            if (read.Add((vars[e.Var!], e.Attr))) preconditions.Add(new AttrEquals(vars[e.Var!], e.Attr, v)); // «прочитанное не изменилось»
            return v;
        }

        Dictionary<string, Value> Attrs(IReadOnlyDictionary<string, Expr>? src)
        {
            var d = new Dictionary<string, Value>();
            foreach (var (k, e) in src ?? new Dictionary<string, Expr>())
            {
                var v = Eval(e);
                if (!v.IsNull) d[k] = v;
            }
            return d;
        }

        void CheckNotProtected(string? v)
        {
            if (!protectSystemElements || v is null || !vars.ContainsKey(v)) return;
            if (WorkingMemory.SystemKind(Elem(v)) is { } kind)
                throw new RuleException($"операция над системным элементом kind={kind} допускается только через proposal (раздел 12.8)");
        }

        // Агент с областью: созданная им вершина вкладывается в первый корень области, иначе агент не увидит
        // собственный результат (и условие not на него не сработает). Явное вложение в правиле имеет приоритет.
        var scopeRoot = attachCreatedToScope ? a.Rule.View.Scope?.Roots.FirstOrDefault() : null;
        var explicitChildren = a.Rule.Def.Ops.Where(o => o.Op == OpNames.Include).Select(o => o.Child).ToHashSet();

        var ops = new List<Operation>();
        var auto = 0;
        foreach (var op in a.Rule.Def.Ops)
        {
            switch (op.Op)
            {
                case OpNames.CreateElement:
                {
                    var alias = op.As is not null ? Alias(op.As) : scopeRoot is not null ? $"$auto{auto++}" : null;
                    ops.Add(new CreateElement
                    {
                        Alias = alias, Attrs = Attrs(op.Attrs),
                        SystemAttrs = op.TypeName is null ? new() : new() { ["type_name"] = op.TypeName },
                    });
                    if (scopeRoot is not null && (op.As is null || !explicitChildren.Contains(op.As)))
                        ops.Add(new Include { Parent = scopeRoot, Child = alias! });
                    break;
                }
                case OpNames.CreateEdge:
                    ops.Add(new CreateEdge
                    {
                        Source = Ref(op.From), Target = Ref(op.To), Alias = op.As is null ? null : Alias(op.As),
                        Attrs = Attrs(op.Attrs), SystemAttrs = op.TypeName is null ? new() : new() { ["type_name"] = op.TypeName },
                    });
                    break;
                case OpNames.Include:
                    CheckNotProtected(op.Parent); CheckNotProtected(op.Child);
                    ops.Add(new Include { Parent = Ref(op.Parent), Child = Ref(op.Child) });
                    break;
                case OpNames.SetAttr:
                    CheckNotProtected(op.Element);
                    ops.Add(new SetAttr { Element = Ref(op.Element), Name = op.Name!, Value = Eval(op.Value!) });
                    break;
                case OpNames.DisableElement:
                    CheckNotProtected(op.Element);
                    ops.Add(new Disable { Element = Ref(op.Element) });
                    break;
                case OpNames.RestoreElement:
                    CheckNotProtected(op.Element);
                    ops.Add(new Restore { Element = Ref(op.Element) });
                    break;
            }
        }
        return new ChangeSet
        {
            ChangeSetId = ChangeSetIdFor(a.RuleId, a.Key, a.TriggerSeq),
            Author = Author.Agent(a.Rule.Agent.Name), Ops = ops, Preconditions = preconditions,
            CauseId = a.TriggerChangeSetId, CascadeDepth = depth, SessionId = $"rule:{a.RuleId}", Source = "agents-env",
            Reason = $"правило '{a.Rule.Def.Name}'",
        };
    }
}
