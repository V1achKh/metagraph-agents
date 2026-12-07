using System.Globalization;
using System.Text.Json.Serialization;

namespace MetagraphStorage;

/// <summary>
/// Значение атрибута: тип по таблице III статьи (string, int, float, bool, datetime, ref) + текст.
/// В БД значение хранится текстом (temporal_mutables.value). Text == null — значение снято.
/// </summary>
public sealed record Value(string Type, string? Text)
{
    public static readonly string[] Types = ["string", "int", "float", "bool", "datetime", "ref"];

    public static Value Null => new("string", null);
    public static Value Str(string s) => new("string", s);
    public static Value Int(long n) => new("int", n.ToString(CultureInfo.InvariantCulture));
    public static Value Float(double d) => new("float", d.ToString("R", CultureInfo.InvariantCulture));
    public static Value Bool(bool b) => new("bool", b ? "true" : "false");
    public static Value DateTime(DateTimeOffset t) => new("datetime", t.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
    /// <summary>Ссылка на элемент по публичному id (или на псевдоним "$x" внутри ChangeSet).</summary>
    public static Value Ref(string id) => new("ref", id);

    public static implicit operator Value(string s) => Str(s);
    public static implicit operator Value(int n) => Int(n);
    public static implicit operator Value(long n) => Int(n);
    public static implicit operator Value(double d) => Float(d);
    public static implicit operator Value(bool b) => Bool(b);
    public static implicit operator Value(DateTimeOffset t) => DateTime(t);

    [JsonIgnore] public bool IsNull => Text is null;

    /// <summary>Значение как объект CLR: string, long, double, bool, DateTimeOffset; ref — string.</summary>
    public object? ToObject() => Text is null ? null : Type switch
    {
        "string" or "ref" => Text,
        "int" => long.Parse(Text, CultureInfo.InvariantCulture),
        "float" => double.Parse(Text, CultureInfo.InvariantCulture),
        "bool" => Text == "true",
        "datetime" => DateTimeOffset.Parse(Text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal),
        _ => throw new InvalidOperationException($"неизвестный тип значения в БД: {Type}"),
    };

    public override string ToString() => Text is null ? "null" : $"{Text}:{Type}";

    internal void Validate()
    {
        if (Array.IndexOf(Types, Type) < 0) throw new InvalidChangeSetException($"неизвестный тип значения: {Type}");
        if (Text is null) return;
        try { _ = ToObject(); }
        catch (Exception e) when (e is FormatException or OverflowException)
        { throw new InvalidChangeSetException($"значение '{Text}' не соответствует типу {Type}"); }
    }
}
