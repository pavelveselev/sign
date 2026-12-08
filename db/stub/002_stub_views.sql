-- Представления контракта поверх таблиц заглушки. Базовые колонки соответствуют db/contract/README.md,
-- остальные колонки вьюхи сервис складывает в JSON атрибутов документа, если они перечислены в классе ленты вьюхи.

CREATE OR REPLACE VIEW sign_incoming_document_v AS
SELECT doc_id,
       doc_type,
       file_name,
       content_hash,
       created_at
  FROM stub_incoming_document;

CREATE OR REPLACE VIEW sign_contract_v AS
SELECT doc_id,
       doc_type,
       file_name,
       content_hash,
       created_at,
       amount,
       counterparty,
       signed_until,
       registered_at,
       approved_at,
       rate,
       note
  FROM stub_contract;
