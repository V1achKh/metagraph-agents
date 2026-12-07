using MetagraphAgents.Net;

namespace MetagraphAgents;

/// <summary>Активация: совпадение правила, готовое к исполнению консеквента.</summary>
/// <param name="Attempt">сколько раз запись отклонялась предусловиями (данные изменились между чтением и записью)</param>
/// <param name="Deferrals">сколько раз исполнение откладывалось из-за временного отказа писателя</param>
/// <param name="NotBefore">не исполнять раньше этого момента (пауза после временного отказа)</param>
public sealed record Activation(CompiledRule Rule, Match Match, long TriggerSeq, Guid? TriggerChangeSetId, int TriggerDepth,
    int Attempt = 0, int Deferrals = 0, DateTime NotBefore = default)
{
    public string RuleId => Rule.Id;
    public string Key => Match.Key;
}

/// <summary>
/// Конфликтное множество (повестка, раздел 12.4). Стратегия разрешения конфликтов: salience (больше — раньше),
/// затем commit_seq события, затем порядок правила в агенте. Цикл среды берёт из повестки ОДНУ активацию,
/// исполняет её, пересопоставляет шаблоны по результату и только потом берёт следующую (цикл «распознать — выполнить»).
/// Поэтому активация, которую сделало недействительной предыдущее срабатывание, снимается раньше, чем до неё дойдёт очередь.
/// Рефракцию ведёт RuleEngine вместе с таблицей rule_activations.
/// </summary>
public sealed class Agenda
{
    private sealed class Order : IComparer<Activation>
    {
        public int Compare(Activation? a, Activation? b)
        {
            if (ReferenceEquals(a, b)) return 0;
            var c = b!.Rule.Def.Salience.CompareTo(a!.Rule.Def.Salience);
            if (c == 0) c = a.TriggerSeq.CompareTo(b.TriggerSeq);
            if (c == 0) c = a.Rule.Order.CompareTo(b.Rule.Order);
            if (c == 0) c = string.CompareOrdinal(a.Key, b.Key);
            if (c == 0) c = string.CompareOrdinal(a.RuleId, b.RuleId);
            return c;
        }
    }

    private readonly object _gate = new();
    private readonly SortedSet<Activation> _pending = new(new Order());
    private readonly Dictionary<(string, string), Activation> _byKey = new();
    private readonly HashSet<(string, string)> _live = new();

    public void Add(Activation a)
    {
        lock (_gate)
        {
            if (!_live.Add((a.RuleId, a.Key))) return;
            _pending.Add(a);
            _byKey[(a.RuleId, a.Key)] = a;
        }
    }

    /// <summary>Вернуть взятую активацию в повестку (отказ предусловий или временный отказ писателя), если совпадение ещё живо.</summary>
    public bool Requeue(Activation a)
    {
        lock (_gate)
        {
            if (!_live.Contains((a.RuleId, a.Key)) || _byKey.ContainsKey((a.RuleId, a.Key))) return false;
            _pending.Add(a);
            _byKey[(a.RuleId, a.Key)] = a;
            return true;
        }
    }

    /// <summary>Совпадение пропало: снять из повестки (если ещё не исполнено) и пометить неживым.</summary>
    public void Retract(string ruleId, string key)
    {
        lock (_gate)
        {
            _live.Remove((ruleId, key));
            if (_byKey.Remove((ruleId, key), out var a)) _pending.Remove(a);
        }
    }

    /// <summary>Жива ли активация (совпадение ещё существует). Проверяется перед исполнением.</summary>
    public bool IsLive(string ruleId, string key)
    {
        lock (_gate) return _live.Contains((ruleId, key));
    }

    public int PendingCount { get { lock (_gate) return _pending.Count; } }

    /// <summary>Взять одну активацию — первую по стратегии среди тех, чьё время пришло. null — готовых нет.</summary>
    public Activation? TakeNext(DateTime now)
    {
        lock (_gate)
        {
            foreach (var a in _pending)
            {
                if (a.NotBefore > now) continue;
                _pending.Remove(a);
                _byKey.Remove((a.RuleId, a.Key));
                return a;
            }
            return null;
        }
    }

    /// <summary>Когда станет готовой ближайшая отложенная активация; null — повестка пуста.</summary>
    public DateTime? NextReadyAt
    {
        get { lock (_gate) return _pending.Count == 0 ? null : _pending.Min(a => a.NotBefore); }
    }

    /// <summary>Очистить повестку целиком (пересинхронизация: совпадения будут вычислены заново).</summary>
    public void Clear()
    {
        lock (_gate) { _pending.Clear(); _byKey.Clear(); _live.Clear(); }
    }

    /// <summary>Забрать все ожидающие активации в порядке стратегии (для тестов и диагностики; среда берёт по одной).</summary>
    public List<Activation> Take()
    {
        lock (_gate)
        {
            var res = _pending.ToList();
            _pending.Clear();
            _byKey.Clear();
            return res;
        }
    }
}
