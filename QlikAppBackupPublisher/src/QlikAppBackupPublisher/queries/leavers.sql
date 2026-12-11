-- İşten ayrılan kullanıcılar. Örnek sorgu: tablo/kolon adlarını kendi kaynağınıza göre değiştirin.
-- Zorunlu kolon: USER_ID (Qlik'teki kullanıcı adı, ör. a12345). İsteğe bağlı: USER_DIRECTORY (ör. SIRKET).
-- USER_DIRECTORY yoksa LeaversJob:DefaultUserDirectory kullanılır. USER_ID "SIRKET\a12345" biçiminde de olabilir.
SELECT 'SIRKET'      AS USER_DIRECTORY,
       p.SICIL_NO    AS USER_ID
FROM   IK_PERSONEL p
WHERE  p.CIKIS_TARIHI IS NOT NULL
  AND  p.CIKIS_TARIHI >= TRUNC(SYSDATE) - 30
