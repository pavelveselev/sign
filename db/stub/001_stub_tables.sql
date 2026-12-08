-- ЗАГЛУШКА внешней стороны (см. db/contract/README.md). Только для разработки и тестов.
-- Выполнять от имени владельца внешней схемы. Таблицы — деталь реализации заглушки:
-- сервис их никогда не трогает, тесты трогают (INSERT входящих документов).

-- Документы с одним базовым набором колонок (вьюха sign_incoming_document_v).
CREATE TABLE stub_incoming_document (
    doc_id        VARCHAR2(200 CHAR)       NOT NULL,
    doc_type      VARCHAR2(100 CHAR)       NOT NULL,
    file_name     VARCHAR2(1000 CHAR),
    content_hash  VARCHAR2(200 CHAR),
    created_at    TIMESTAMP WITH TIME ZONE DEFAULT SYSTIMESTAMP NOT NULL,
    CONSTRAINT stub_incoming_document_pk PRIMARY KEY (doc_type, doc_id)
);

CREATE INDEX stub_incoming_document_created_ix ON stub_incoming_document (created_at);

-- Договоры: числовой идентификатор и дополнительные колонки (вьюха sign_contract_v).
CREATE TABLE stub_contract (
    doc_id         NUMBER(19)               NOT NULL,
    doc_type       VARCHAR2(100 CHAR)       NOT NULL,
    file_name      VARCHAR2(1000 CHAR),
    content_hash   VARCHAR2(200 CHAR),
    created_at     TIMESTAMP WITH TIME ZONE DEFAULT SYSTIMESTAMP NOT NULL,
    amount         NUMBER(18, 2),
    counterparty   VARCHAR2(200 CHAR),
    signed_until   DATE,
    registered_at  TIMESTAMP(6),
    approved_at    TIMESTAMP(6) WITH TIME ZONE,
    rate           BINARY_DOUBLE,
    note           CLOB,
    CONSTRAINT stub_contract_pk PRIMARY KEY (doc_type, doc_id)
);

CREATE INDEX stub_contract_created_ix ON stub_contract (created_at);

-- Результаты подписания, которые сервис передаёт процедурами записи (003_stub_procedures.sql).
CREATE TABLE stub_signature_result (
    doc_type          VARCHAR2(100 CHAR)  NOT NULL,
    doc_id            VARCHAR2(200 CHAR)  NOT NULL,
    source            VARCHAR2(30 CHAR)   NOT NULL,
    status            VARCHAR2(30 CHAR)   NOT NULL,
    signature         BLOB                NOT NULL,
    signature_name    VARCHAR2(1000 CHAR) NOT NULL,
    signature_sha256  VARCHAR2(64 CHAR)   NOT NULL,
    request_id        VARCHAR2(64 CHAR)   NOT NULL,
    calls             NUMBER(10)          DEFAULT 1 NOT NULL,
    updated_at        TIMESTAMP WITH TIME ZONE DEFAULT SYSTIMESTAMP NOT NULL,
    CONSTRAINT stub_signature_result_pk PRIMARY KEY (doc_type, doc_id)
);
