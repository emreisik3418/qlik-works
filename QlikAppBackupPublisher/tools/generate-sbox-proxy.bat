@echo off
rem ------------------------------------------------------------------
rem  Sbox (HsmService) WCF istemci sınıflarını WSDL'den .NET 8 için üretir.
rem  Çıktı: <proje klasörü>\Sbox\HsmServiceProxy.cs  (namespace QlikAppBackupPublisher.Sbox)
rem
rem  Kullanım:
rem    generate-sbox-proxy.bat <WSDL adresi veya dosya yolu> [QlikAppBackupPublisher.csproj klasoru]
rem  Örnek:
rem    generate-sbox-proxy.bat "http://SBOX-SUNUCU/HsmService.svc?wsdl"
rem    generate-sbox-proxy.bat C:\dev\libs\sbox\HsmService.wsdl
rem
rem  Gereken araç (bir kez):  dotnet tool install --global dotnet-svcutil
rem  Not: universe-object-mapping\unv-csharp'taki svcutil.exe çıktısı .NET Framework içindir, burada kullanılmaz.
rem  Üretilen dosya .gitignore'da; her makinede bir kez çalıştırmanız yeterli.
rem ------------------------------------------------------------------
setlocal

if "%~1"=="" (
  echo Kullanim: %~nx0 ^<WSDL adresi veya dosya yolu^>
  exit /b 2
)

where dotnet-svcutil >nul 2>nul
if errorlevel 1 (
  echo [HATA] dotnet-svcutil bulunamadi. Kurulum: dotnet tool install --global dotnet-svcutil
  exit /b 1
)

rem Proje klasörü: 2. parametre verilmişse o, yoksa bu betiğin üst klasöründe QlikAppBackupPublisher.csproj aranır
set "PROJDIR=%~2"
if not defined PROJDIR for /f "delims=" %%p in ('dir /s /b "%~dp0..\QlikAppBackupPublisher.csproj" 2^>nul') do if not defined PROJDIR set "PROJDIR=%%~dpp"
if not defined PROJDIR (
  echo [HATA] QlikAppBackupPublisher.csproj bulunamadi. Proje klasorunu 2. parametre olarak verin:
  echo        %~nx0 ^<WSDL^> ^<QlikAppBackupPublisher.csproj klasoru^>
  exit /b 2
)
if not exist "%PROJDIR%\QlikAppBackupPublisher.csproj" (
  echo [HATA] "%PROJDIR%" icinde QlikAppBackupPublisher.csproj yok.
  exit /b 2
)
set "OUTDIR=%PROJDIR%\Sbox"
if not exist "%OUTDIR%" mkdir "%OUTDIR%"
echo Proje: %PROJDIR%
set "WORK=%TEMP%\qabp-svcutil-%RANDOM%%RANDOM%"
mkdir "%WORK%" || exit /b 1

rem Proje dosyasını değiştirmemesi için araç boş bir geçici klasörde çalıştırılır, sonra sadece .cs kopyalanır.
pushd "%WORK%"
dotnet-svcutil "%~1" --outputDir "%WORK%\out" --outputFile HsmServiceProxy.cs --namespace "*,QlikAppBackupPublisher.Sbox" --sync --noLogo
set "RC=%ERRORLEVEL%"
popd

if not "%RC%"=="0" (
  echo [HATA] Proxy uretilemedi. Gecici klasor: %WORK%
  exit /b 1
)

set "GEN="
for /f "delims=" %%f in ('dir /s /b "%WORK%\HsmServiceProxy.cs" 2^>nul') do if not defined GEN set "GEN=%%f"
if not defined GEN (
  echo [HATA] Uretilen HsmServiceProxy.cs bulunamadi. Gecici klasor: %WORK%
  exit /b 1
)

copy /y "%GEN%" "%OUTDIR%\HsmServiceProxy.cs" >nul || exit /b 1
rmdir /s /q "%WORK%"

echo [OK] Uretildi: %OUTDIR%\HsmServiceProxy.cs
echo      Simdi projeyi yeniden derleyin (dotnet build / publish).
exit /b 0
