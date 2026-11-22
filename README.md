<img width="1919" height="1059" alt="image" src="https://github.com/user-attachments/assets/07869921-9deb-4fe9-b8dd-43446fce863e" /># AnimaCard

Motor ligero de animaciones sobre el escritorio para Windows 10/11 con Direct3D 11 y DirectComposition.

## Arquitectura

- **`src/AnimaCard.Engine`**: Motor overlay sin interfaz (Direct3D 11 + DirectComposition), decodificadores nativos APNG/GIF con pausa automática por oclusión, recorte respetando la barra de tareas y servidor IPC por Named Pipe.
- **`src/AnimaCard.Studio`**: Interfaz de escritorio (WinForms) para gestionar capas, biblioteca local y descargas de Workshop.
- **`src/AnimaCard.Shared`**: Contrato IPC, modelos y rutas compartidas.

## Requisitos

- Windows 10 / 11 (x64)
- [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)

## Compilar y ejecutar

```powershell
dotnet build AnimaCard.sln -c Release
.\bin\Release\AnimaCard.Engine.exe
```

## Versionado

La versión del proyecto se centraliza en `Directory.Build.props` (`VersionPrefix` / `VersionSuffix`).

<img width="1919" height="1059" alt="image" src="https://github.com/user-attachments/assets/79783ad5-02da-4045-acc6-754f2738bced" />
