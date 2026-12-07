-- Схема хранилища метаграфов: схема статьи (REEPE 2024) как есть + индексы раздела 5.2
-- архитектуры v2 + служебные таблицы сервиса (раздел 5.1: не часть модели).

-- ---------- Схема статьи ----------------------------------------------------

CREATE TABLE nodetypes (
    nodetypeid int PRIMARY KEY,
    value      text NOT NULL
);
INSERT INTO nodetypes VALUES (0, 'vertex/metavertex'), (1, 'edge'), (2, 'metaedge');

CREATE TABLE nodes (
    nodeid   bigserial PRIMARY KEY,
    id       text UNIQUE NOT NULL,            -- публичный ключ: UUID
    nodetype int NOT NULL REFERENCES nodetypes
);

-- Таблица II статьи
CREATE TABLE linktypes (
    linktypeid int PRIMARY KEY,
    value      text NOT NULL
);
INSERT INTO linktypes VALUES
    (0, 'metavertex includes element'),          -- nodeid1 = метавершина, nodeid2 = вложенный элемент
    (1, 'edge -> source vertex/metavertex'),     -- nodeid1 = ребро, nodeid2 = начало
    (2, 'edge -> destination vertex/metavertex'),-- nodeid1 = ребро, nodeid2 = конец
    (3, 'metaedge includes element'),            -- nodeid1 = метаребро, nodeid2 = вложенный элемент
    (4, 'metaedge source set member'),           -- nodeid1 = метаребро, nodeid2 = вершина/метавершина начала
    (5, 'metaedge destination set member');      -- nodeid1 = метаребро, nodeid2 = вершина/метавершина конца

CREATE TABLE linkpoints (
    linkid   bigserial PRIMARY KEY,
    nodeid1  bigint NOT NULL REFERENCES nodes,
    nodeid2  bigint NOT NULL REFERENCES nodes,
    id1      text NOT NULL,
    id2      text NOT NULL,
    linktype int NOT NULL REFERENCES linktypes
);

CREATE TABLE attributes (
    attrid bigserial PRIMARY KEY,
    nodeid bigint NOT NULL REFERENCES nodes,
    id     text NOT NULL,                      -- публичный ключ элемента-владельца
    system boolean NOT NULL DEFAULT false,
    name   text NOT NULL
);

CREATE TABLE temporal_mutables (
    tmid   bigserial PRIMARY KEY,
    attrid bigint NOT NULL REFERENCES attributes,
    type   text NOT NULL,                      -- таблица III: string|int|float|bool|datetime|ref
    value  text,                               -- значение текстом
    time   timestamptz NOT NULL
);

CREATE TABLE immstatuses (
    immstatusid int PRIMARY KEY,
    value       text NOT NULL
);
INSERT INTO immstatuses VALUES (0, 'added'), (1, 'disabled'), (2, 'restored');

CREATE TABLE temporal_immutables (
    tiid      bigserial PRIMARY KEY,
    nodeid    bigint REFERENCES nodes,
    linkid    bigint REFERENCES linkpoints,
    immstatus int NOT NULL REFERENCES immstatuses,
    time      timestamptz NOT NULL,
    CHECK ((nodeid IS NULL) <> (linkid IS NULL))
);

CREATE TABLE timetable (
    tid        bigserial PRIMARY KEY,
    time_label text NOT NULL,
    time       timestamptz NOT NULL
);

-- ---------- Индексы (раздел 5.2) -------------------------------------------

CREATE INDEX linkpoints_n1_lt ON linkpoints (nodeid1, linktype);
CREATE INDEX linkpoints_n2_lt ON linkpoints (nodeid2, linktype);
CREATE INDEX attributes_node_name ON attributes (nodeid, name);
CREATE INDEX attributes_name_node ON attributes (name, nodeid);
-- текущее значение — один спуск по индексу с LIMIT 1; tmid различает записи с одним временем
CREATE INDEX temporal_mutables_cur ON temporal_mutables (attrid, time DESC, tmid DESC);
CREATE INDEX temporal_immutables_node ON temporal_immutables (nodeid, time DESC, tiid DESC)
    WHERE nodeid IS NOT NULL;
CREATE INDEX temporal_immutables_link ON temporal_immutables (linkid, time DESC, tiid DESC)
    WHERE linkid IS NOT NULL;

-- ---------- Служебные таблицы сервиса (разделы 5.1, 7, 11) ------------------

-- Номер ChangeSet. Берётся внутри транзакции записи; дыры возможны от отклонённых ChangeSet.
CREATE SEQUENCE commit_seq_seq;

-- Идемпотентность и происхождение (6, 7.3). Окно дедупликации = срок хранения outbox (7 дней).
CREATE TABLE applied_changesets (
    changeset_id uuid PRIMARY KEY,
    commit_seq   bigint NOT NULL UNIQUE,
    commit_time  timestamptz NOT NULL,
    author_kind  text NOT NULL CHECK (author_kind IN ('user', 'agent', 'llm', 'system')),
    author_id    text NOT NULL,
    session_id   text,
    cause_id     uuid,
    source       text,
    reason       text,
    op_count     int NOT NULL,
    created      jsonb NOT NULL DEFAULT '{}'   -- alias -> id: повтор ChangeSet возвращает тот же результат
);

-- Outbox пишется в той же транзакции, что и изменение (раздел 11).
-- Одна строка = одно событие; все события одного ChangeSet несут один commit_seq.
CREATE TABLE outbox (
    seq           bigserial PRIMARY KEY,
    commit_seq    bigint NOT NULL,
    time          timestamptz NOT NULL,
    event_type    text NOT NULL,
    author_kind   text NOT NULL,
    author_id     text NOT NULL,
    cause_id      uuid,
    cascade_depth int NOT NULL DEFAULT 0,
    payload       jsonb NOT NULL
);
CREATE INDEX outbox_commit ON outbox (commit_seq);

-- Отметка очистки outbox: максимальный удалённый commit_seq (раздел 11, «догон»).
CREATE TABLE outbox_purge_mark (
    only_row           boolean PRIMARY KEY DEFAULT true CHECK (only_row),
    max_purged_commit_seq bigint NOT NULL DEFAULT 0
);
INSERT INTO outbox_purge_mark DEFAULT VALUES;

CREATE TABLE consumer_offsets (
    consumer text PRIMARY KEY,
    last_seq bigint NOT NULL DEFAULT 0
);

CREATE TABLE dead_letters (
    id         bigserial PRIMARY KEY,
    consumer   text NOT NULL,
    outbox_seq bigint NOT NULL,
    error      text,
    failed_at  timestamptz NOT NULL DEFAULT now()
);
