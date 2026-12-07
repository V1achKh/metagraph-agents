-- Служебные таблицы среды агентов (раздел 5.1, 12.4, 12.7). Не часть модели метаграфа.

-- Рефракция (pending — отдано в повестку, fired/failed — исполнено): одно совпадение (правило + набор id) срабатывает один раз, пока существует.
-- Переживает перезапуск agents-env.
CREATE TABLE rule_activations (
    rule_id    text NOT NULL,
    match_key  text NOT NULL,
    state      text NOT NULL CHECK (state IN ('pending', 'fired', 'failed')),
    commit_seq bigint NOT NULL,               -- commit_seq события, породившего срабатывание
    fired_at   timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (rule_id, match_key)
);

-- Журнал запусков (12.6 Run Journal)
CREATE TABLE rule_runs (
    run_id        bigserial PRIMARY KEY,
    rule_id       text NOT NULL,
    match_key     text NOT NULL,
    trigger_seq   bigint NOT NULL,
    status        text NOT NULL,              -- Succeeded | Failed | Rejected | Skipped
    changeset_id  uuid,
    result_seq    bigint,
    error         text,
    cascade_depth int NOT NULL DEFAULT 0,
    started_at    timestamptz NOT NULL DEFAULT now(),
    duration_ms   double precision
);
