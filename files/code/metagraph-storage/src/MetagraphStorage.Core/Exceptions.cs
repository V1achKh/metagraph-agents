namespace MetagraphStorage;

public class StorageException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>ChangeSet отклонён целиком (откат). Повтор того же ChangeSet бессмысленен.</summary>
public class ChangeSetRejectedException(string reason, int? opIndex = null)
    : StorageException(opIndex is null ? reason : $"{reason} (операция #{opIndex})")
{
    public string Reason { get; } = reason;
    public int? OpIndex { get; } = opIndex;
}

/// <summary>Не выполнено предусловие ChangeSet (раздел 7.1).</summary>
public class PreconditionFailedException(string reason) : ChangeSetRejectedException(reason);

/// <summary>Некорректная операция: неизвестная ссылка, неверный тип, цикл вложенности и т. п.</summary>
public class InvalidChangeSetException(string reason, int? opIndex = null) : ChangeSetRejectedException(reason, opIndex);

/// <summary>Очередь писателя переполнена. В REST — 503 + Retry-After (раздел 7.2).</summary>
public class WriterBusyException() : StorageException("очередь писателя переполнена");

/// <summary>Писатель не принимает запись (нет блокировки, переподключение, остановка).
/// Клиент повторяет запрос с тем же changeset_id (раздел 7.3).</summary>
public class WriterUnavailableException(string message, Exception? inner = null) : StorageException(message, inner);

/// <summary>Другой экземпляр уже держит сессионную блокировку писателя.</summary>
public class WriterLockNotAcquiredException() : WriterUnavailableException("блокировка писателя занята другим экземпляром");
