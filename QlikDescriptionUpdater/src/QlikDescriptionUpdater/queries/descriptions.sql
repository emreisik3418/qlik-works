-- QlikDescriptionUpdater kaynak sorgusu.
-- İki kolon döndürmeli: APP_ID (Qlik app GUID'i) ve DESCRIPTION (app'te görünmesi gereken güncel açıklama).
-- Kolon adları appsettings.json'daki Source:AppIdColumn / Source:DescriptionColumn ile eşleşmeli (büyük/küçük harf önemsiz).
-- Her app için TEK satır döndürün; aynı APP_ID farklı açıklamalarla gelirse o app güncellenmez.
-- Sorgu yalnızca okunur; salt okuma yetkili bir veritabanı kullanıcısı önerilir.
--
-- Örnek (tablo/kolon adlarını kendi şemanıza göre değiştirin):

SELECT
    r.QLIK_APP_ID   AS APP_ID,
    r.DESCRIPTION   AS DESCRIPTION
FROM QLIK_REPORT_CATALOG r
WHERE r.IS_ACTIVE = 1
