-- İşten ayrılan kullanıcılar. Tablo/kolon adlarını kendi kaynağınıza göre değiştirin; şema adını yazın.
-- Zorunlu kolon: USER_ID = Qlik'teki kullanıcı adı. Sicil Qlik kullanıcı adıyla birebir aynı değilse burada
-- dönüştürün (ör. 'N' || SICIL_NO). USER_DIRECTORY kolonu yoksa LeaversJob:UserDirectories kullanılır.
-- Kontrol: "QlikAppBackupPublisher.exe ping" sorguyu çalıştırır ve ilk kullanıcıların Qlik'te olup olmadığını yazar.
SELECT TO_CHAR(p.SICIL_NO) AS USER_ID
FROM   IK_SEMA.IK_PERSONEL p
WHERE  p.ISTEN_AYRILIS_TARIHI IS NOT NULL
  AND  p.ISTEN_AYRILIS_TARIHI >= TRUNC(SYSDATE) - 30
