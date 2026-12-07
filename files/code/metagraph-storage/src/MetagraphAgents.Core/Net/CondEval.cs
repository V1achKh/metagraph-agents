using MetagraphAgents.Rules;
using MetagraphStorage;

namespace MetagraphAgents.Net;

/// <summary>Проверка условий на атрибуты. Общая для альфа-сети и эталонного прогона.</summary>
public static class CondEval
{
    public static bool Test(ElementInfo e, Cond c)
    {
        var v = e.Get(c.Attr);
        return c.Op switch
        {
            "exists" => v is not null,
            "missing" => v is null,
            _ => v is not null && c.Value is not null && Compare(v, c.Value, c.Op),
        };
    }

    public static bool Compare(Value a, Value b, string op)
    {
        if (a.Text is null || b.Text is null) return false;
        int? c;
        if (IsNum(a) && IsNum(b))
            c = a.Type == "int" && b.Type == "int"
                ? ((long)a.ToObject()!).CompareTo((long)b.ToObject()!)
                : Num(a).CompareTo(Num(b));
        else if (a.Type == b.Type && a.Type is "string" or "ref")
            c = Math.Sign(string.CompareOrdinal(a.Text, b.Text));
        else if (a.Type == b.Type && a.Type == "datetime")
            c = ((DateTimeOffset)a.ToObject()!).CompareTo((DateTimeOffset)b.ToObject()!);
        else if (a.Type == b.Type && a.Type == "bool")
        {
            if (op is "=") return a.Text == b.Text;
            if (op is "!=") return a.Text != b.Text;
            return false; // у bool нет порядка
        }
        else c = null;                                 // несравнимые типы: любое сравнение ложно
        if (c is not { } r) return false;
        return op switch { "=" => r == 0, "!=" => r != 0, "<" => r < 0, "<=" => r <= 0, ">" => r > 0, ">=" => r >= 0, _ => false };
    }

    private static bool IsNum(Value v) => v.Type is "int" or "float";
    private static double Num(Value v) => v.Type == "int" ? (long)v.ToObject()! : (double)v.ToObject()!;

    public static bool TestJoin(JoinCond j, ElementInfo left, ElementInfo right)
    {
        var a = left.Get(j.LeftAttr);
        var b = right.Get(j.RightAttr);
        return a is not null && b is not null && Compare(a, b, j.Op);
    }

    public static string? TypeNameOf(ElementInfo e) => e.Get("type_name")?.Text;
}
