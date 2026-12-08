-- Процедуры записи результата, по одной на вьюху входящих документов (db/contract/README.md).
-- Заглушка: обе пишут в stub_signature_result. Повторный вызов для того же документа не создаёт дубликат
-- (MERGE по doc_type, doc_id), а считает вызовы в calls. COMMIT не делается: транзакцию фиксирует сервис.

CREATE OR REPLACE PROCEDURE sign_document_set_signed(
    p_doc_id           IN VARCHAR2,
    p_doc_type         IN VARCHAR2,
    p_status           IN VARCHAR2,
    p_signature        IN BLOB,
    p_signature_name   IN VARCHAR2,
    p_signature_sha256 IN VARCHAR2,
    p_request_id       IN VARCHAR2)
AS
BEGIN
    MERGE INTO stub_signature_result r
    USING (SELECT p_doc_type AS doc_type, p_doc_id AS doc_id FROM dual) s
       ON (r.doc_type = s.doc_type AND r.doc_id = s.doc_id)
     WHEN MATCHED THEN UPDATE SET
          r.status = p_status, r.signature = p_signature, r.signature_name = p_signature_name,
          r.signature_sha256 = p_signature_sha256, r.request_id = p_request_id,
          r.calls = r.calls + 1, r.updated_at = SYSTIMESTAMP
     WHEN NOT MATCHED THEN INSERT
          (doc_type, doc_id, source, status, signature, signature_name, signature_sha256, request_id)
          VALUES (p_doc_type, p_doc_id, 'document', p_status, p_signature, p_signature_name,
                  p_signature_sha256, p_request_id);
END;
/

CREATE OR REPLACE PROCEDURE sign_contract_set_signed(
    p_doc_id           IN VARCHAR2,
    p_doc_type         IN VARCHAR2,
    p_status           IN VARCHAR2,
    p_signature        IN BLOB,
    p_signature_name   IN VARCHAR2,
    p_signature_sha256 IN VARCHAR2,
    p_request_id       IN VARCHAR2)
AS
BEGIN
    MERGE INTO stub_signature_result r
    USING (SELECT p_doc_type AS doc_type, p_doc_id AS doc_id FROM dual) s
       ON (r.doc_type = s.doc_type AND r.doc_id = s.doc_id)
     WHEN MATCHED THEN UPDATE SET
          r.status = p_status, r.signature = p_signature, r.signature_name = p_signature_name,
          r.signature_sha256 = p_signature_sha256, r.request_id = p_request_id,
          r.calls = r.calls + 1, r.updated_at = SYSTIMESTAMP
     WHEN NOT MATCHED THEN INSERT
          (doc_type, doc_id, source, status, signature, signature_name, signature_sha256, request_id)
          VALUES (p_doc_type, p_doc_id, 'contract', p_status, p_signature, p_signature_name,
                  p_signature_sha256, p_request_id);
END;
/
