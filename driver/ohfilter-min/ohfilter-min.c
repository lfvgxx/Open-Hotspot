/*
 * ohfilter-min.c - Variante minima de diagnostico de carga.
 * DriverEntry solo registra LastInitStage=99/LastInitStatus en la
 * clave de su propio servicio (ruta fija, ZwCreateKey) y devuelve
 * STATUS_SUCCESS. Sin NDIS, sin dispositivo, sin imports exoticos:
 * aisla "el loader de Windows carga una imagen compilada/firmada
 * con nuestro toolchain" de "la logica de ohfilter falla".
 * Licencia MIT. Clean-room, codigo original.
 */
#include <ntddk.h>

static VOID OhMinRecord(ULONG Stage, NTSTATUS Status)
{
    UNICODE_STRING KeyPath;
    UNICODE_STRING Name;
    OBJECT_ATTRIBUTES Attr;
    HANDLE Key = NULL;
    NTSTATUS S;

    RtlInitUnicodeString(&KeyPath,
        L"\\Registry\\Machine\\SYSTEM\\CurrentControlSet\\Services\\OhFilterMin");
    InitializeObjectAttributes(&Attr, &KeyPath,
        OBJ_CASE_INSENSITIVE | OBJ_KERNEL_HANDLE, NULL, NULL);
    S = ZwCreateKey(&Key, KEY_SET_VALUE, &Attr, 0, NULL,
                    REG_OPTION_NON_VOLATILE, NULL);
    if (!NT_SUCCESS(S)) {
        DbgPrintEx(DPFLTR_IHVDRIVER_ID, DPFLTR_ERROR_LEVEL,
                   "ohfilter-min: ZwCreateKey fallo 0x%08x\n", S);
        return;
    }
    RtlInitUnicodeString(&Name, L"LastInitStage");
    ZwSetValueKey(Key, &Name, 0, REG_DWORD, &Stage, sizeof(Stage));
    RtlInitUnicodeString(&Name, L"LastInitStatus");
    ZwSetValueKey(Key, &Name, 0, REG_DWORD, &Status, sizeof(Status));
    ZwClose(Key);
}

static VOID OhMinUnload(PDRIVER_OBJECT DriverObject)
{
    UNREFERENCED_PARAMETER(DriverObject);
    OhMinRecord(100, STATUS_SUCCESS);
}

NTSTATUS DriverEntry(PDRIVER_OBJECT DriverObject,
                     PUNICODE_STRING RegistryPath)
{
    UNREFERENCED_PARAMETER(RegistryPath);
    DbgPrintEx(DPFLTR_IHVDRIVER_ID, DPFLTR_INFO_LEVEL,
               "ohfilter-min: DriverEntry\n");
    OhMinRecord(99, STATUS_SUCCESS);
    DriverObject->DriverUnload = OhMinUnload;
    return STATUS_SUCCESS;
}
