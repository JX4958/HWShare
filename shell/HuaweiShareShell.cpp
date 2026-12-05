#include <windows.h>
#include <shobjidl.h>
#include <shlobj.h>
#include <shlwapi.h>
#include <new>
#include <string>
#include <vector>

#pragma comment(lib, "ole32.lib")
#pragma comment(lib, "oleaut32.lib")
#pragma comment(lib, "shell32.lib")
#pragma comment(lib, "shlwapi.lib")
#pragma comment(lib, "advapi32.lib")

// {62ACFC11-1318-40B6-AAD6-040F5A19BE04}
static const CLSID CLSID_HWShareCommand =
{ 0x62acfc11, 0x1318, 0x40b6, { 0xaa, 0xd6, 0x04, 0x0f, 0x5a, 0x19, 0xbe, 0x04 } };

// {E416CFB1-6AC5-4903-977A-E3C43EE14C47}
static const GUID GUID_HWShareCommand =
{ 0xe416cfb1, 0x6ac5, 0x4903, { 0x97, 0x7a, 0xe3, 0xc4, 0x3e, 0xe1, 0x4c, 0x47 } };

static HINSTANCE g_hInstance = nullptr;
static LONG g_cRef = 0;

static bool g_logEnabled = []()
{
    wchar_t value[16] = {};
    DWORD length = GetEnvironmentVariableW(L"HWSHARE_SHELL_LOG", value, _countof(value));
    return length > 0 && (value[0] == L'1' || value[0] == L't' || value[0] == L'T');
}();

static void LogLine(const std::wstring& text)
{
    if (!g_logEnabled)
        return;
    HANDLE file = CreateFileW(
        L"C:\\ProgramData\\HWShareShell.log",
        FILE_APPEND_DATA,
        FILE_SHARE_READ | FILE_SHARE_WRITE,
        nullptr,
        OPEN_ALWAYS,
        FILE_ATTRIBUTE_NORMAL,
        nullptr);
    if (file != INVALID_HANDLE_VALUE)
    {
        DWORD written = 0;
        WriteFile(file, text.c_str(), static_cast<DWORD>(text.size() * sizeof(wchar_t)), &written, nullptr);
        CloseHandle(file);
    }
}

static std::wstring GetModuleDirectory()
{
    wchar_t path[MAX_PATH * 4] = {};
    DWORD length = GetModuleFileNameW(g_hInstance, path, _countof(path));
    if (length == 0 || length == _countof(path))
        return L"";
    PathRemoveFileSpecW(path);
    return path;
}

static std::wstring GetModulePath()
{
    wchar_t path[MAX_PATH * 4] = {};
    DWORD length = GetModuleFileNameW(g_hInstance, path, _countof(path));
    if (length == 0 || length == _countof(path))
        return L"";
    return path;
}

static std::wstring GetInstalledAppPath()
{
    wchar_t configured[MAX_PATH * 4] = {};
    GetPrivateProfileStringW(
        L"app", L"path", L"",
        configured, _countof(configured),
        L"C:\\ProgramData\\HWShare\\install.ini");
    if (GetFileAttributesW(configured) != INVALID_FILE_ATTRIBUTES)
        return configured;

    HKEY key = nullptr;
    if (RegOpenKeyExW(HKEY_LOCAL_MACHINE, L"SOFTWARE\\HWShare", 0, KEY_READ, &key) != ERROR_SUCCESS)
        return L"";

    wchar_t directory[MAX_PATH * 4] = {};
    DWORD bytes = sizeof(directory);
    DWORD type = 0;
    std::wstring app;
    if (RegQueryValueExW(key, L"InstallDir", nullptr, &type,
            reinterpret_cast<LPBYTE>(directory), &bytes) == ERROR_SUCCESS && type == REG_SZ)
    {
        app = directory;
        if (!app.empty() && app.back() != L'\\')
            app += L'\\';
        app += L"HuaweiShare.exe";
    }
    RegCloseKey(key);

    return GetFileAttributesW(app.c_str()) != INVALID_FILE_ATTRIBUTES ? app : L"";
}

static std::wstring GetAppPath()
{
    // 优先启动已安装的普通 exe，任务栏图标与主程序一致；直接启动 MSIX 包内 exe 会被套色块。
    std::wstring installed = GetInstalledAppPath();
    if (!installed.empty())
        return installed;

    std::wstring directory = GetModuleDirectory();
    if (directory.empty())
        return L"";
    std::wstring app = directory + L"\\HuaweiShare.exe";
    return GetFileAttributesW(app.c_str()) != INVALID_FILE_ATTRIBUTES ? app : L"";
}

static bool IsRegularFile(const std::wstring& path)
{
    DWORD attributes = GetFileAttributesW(path.c_str());
    return attributes != INVALID_FILE_ATTRIBUTES && !(attributes & FILE_ATTRIBUTE_DIRECTORY);
}

static std::vector<std::wstring> GetSelectedFiles(IShellItemArray* items, bool firstOnly = false)
{
    std::vector<std::wstring> files;
    if (items == nullptr)
        return files;

    DWORD count = 0;
    if (FAILED(items->GetCount(&count)))
        return files;
    LogLine(L"GetSelectedFiles count=" + std::to_wstring(count) + L"\n");

    for (DWORD index = 0; index < count; ++index)
    {
        IShellItem* item = nullptr;
        if (FAILED(items->GetItemAt(index, &item)) || item == nullptr)
            continue;

        LPWSTR displayName = nullptr;
        if (SUCCEEDED(item->GetDisplayName(SIGDN_FILESYSPATH, &displayName)) && displayName != nullptr)
        {
            if (IsRegularFile(displayName))
            {
                files.emplace_back(displayName);
                CoTaskMemFree(displayName);
                item->Release();
                if (firstOnly)
                    break;
                continue;
            }
            CoTaskMemFree(displayName);
        }
        item->Release();
    }
    return files;
}

class CShellCommand final : public IExplorerCommand
{
public:
    CShellCommand() { InterlockedIncrement(&g_cRef); }
    ~CShellCommand() { InterlockedDecrement(&g_cRef); }

    STDMETHODIMP QueryInterface(REFIID riid, void** ppvObject) override
    {
        if (ppvObject == nullptr)
            return E_POINTER;
        *ppvObject = nullptr;
        if (IsEqualIID(riid, IID_IUnknown) || IsEqualIID(riid, IID_IExplorerCommand))
        {
            *ppvObject = static_cast<IExplorerCommand*>(this);
            AddRef();
            return S_OK;
        }
        return E_NOINTERFACE;
    }

    STDMETHODIMP_(ULONG) AddRef() override
    {
        return static_cast<ULONG>(InterlockedIncrement(&m_ref));
    }

    STDMETHODIMP_(ULONG) Release() override
    {
        LONG count = InterlockedDecrement(&m_ref);
        if (count == 0)
            delete this;
        return static_cast<ULONG>(count);
    }

    STDMETHODIMP GetTitle(IShellItemArray*, LPWSTR* ppszName) override
    {
        LogLine(L"GetTitle called\n");
        if (ppszName == nullptr)
            return E_POINTER;
        *ppszName = nullptr;
        return SHStrDupW(L"发送到华为设备", ppszName);
    }

    STDMETHODIMP GetIcon(IShellItemArray*, LPWSTR* ppszIcon) override
    {
        LogLine(L"GetIcon called\n");
        if (ppszIcon == nullptr)
            return E_POINTER;
        *ppszIcon = nullptr;
        std::wstring module = GetModulePath();
        if (module.empty())
            return S_FALSE;
        std::wstring icon = module + L",-103";
        LogLine(L"GetIcon -> " + icon + L"\n");
        return SHStrDupW(icon.c_str(), ppszIcon);
    }

    STDMETHODIMP GetToolTip(IShellItemArray*, LPWSTR* ppszInfotip) override
    {
        if (ppszInfotip == nullptr)
            return E_POINTER;
        *ppszInfotip = nullptr;
        return S_OK;
    }

    STDMETHODIMP GetCanonicalName(GUID* pguidCommandName) override
    {
        if (pguidCommandName == nullptr)
            return E_POINTER;
        *pguidCommandName = GUID_HWShareCommand;
        return S_OK;
    }

    STDMETHODIMP GetState(IShellItemArray* psiItemArray, BOOL, EXPCMDSTATE* pCmdState) override
    {
        if (pCmdState == nullptr)
            return E_POINTER;
        std::vector<std::wstring> files = GetSelectedFiles(psiItemArray, true);
        LogLine(L"GetState called files=" + std::to_wstring(files.size()) + L"\n");
        *pCmdState = GetAppPath().empty() || files.empty()
            ? ECS_HIDDEN
            : ECS_ENABLED;
        return S_OK;
    }

    STDMETHODIMP Invoke(IShellItemArray* psiItemArray, IBindCtx*) override
    {
        LogLine(L"Invoke called\n");        std::wstring app = GetAppPath();
        if (app.empty())
            return HRESULT_FROM_WIN32(ERROR_FILE_NOT_FOUND);

        std::vector<std::wstring> files = GetSelectedFiles(psiItemArray);
        if (files.empty())
            return S_OK;

        std::wstring commandLine = L"\"" + app + L"\" --send";
        for (const std::wstring& file : files)
            commandLine += L" \"" + file + L"\"";

        STARTUPINFOW startup = {};
        startup.cb = sizeof(startup);
        PROCESS_INFORMATION process = {};
        BOOL started = CreateProcessW(
            app.c_str(),
            commandLine.data(),
            nullptr,
            nullptr,
            FALSE,
            CREATE_NO_WINDOW,
            nullptr,
            nullptr,
            &startup,
            &process);
        if (!started)
            return HRESULT_FROM_WIN32(GetLastError());

        CloseHandle(process.hThread);
        CloseHandle(process.hProcess);
        return S_OK;
    }

    STDMETHODIMP GetFlags(EXPCMDFLAGS* pFlags) override
    {
        if (pFlags == nullptr)
            return E_POINTER;
        *pFlags = ECF_DEFAULT;
        return S_OK;
    }

    STDMETHODIMP EnumSubCommands(IEnumExplorerCommand** ppEnum) override
    {
        if (ppEnum == nullptr)
            return E_POINTER;
        *ppEnum = nullptr;
        return E_NOTIMPL;
    }

private:
    LONG m_ref = 1;
};

class CClassFactory final : public IClassFactory
{
public:
    CClassFactory() { InterlockedIncrement(&g_cRef); }
    ~CClassFactory() { InterlockedDecrement(&g_cRef); }

    STDMETHODIMP QueryInterface(REFIID riid, void** ppvObject) override
    {
        if (ppvObject == nullptr)
            return E_POINTER;
        *ppvObject = nullptr;
        if (IsEqualIID(riid, IID_IUnknown) || IsEqualIID(riid, IID_IClassFactory))
        {
            *ppvObject = static_cast<IClassFactory*>(this);
            AddRef();
            return S_OK;
        }
        return E_NOINTERFACE;
    }

    STDMETHODIMP_(ULONG) AddRef() override
    {
        return static_cast<ULONG>(InterlockedIncrement(&m_ref));
    }

    STDMETHODIMP_(ULONG) Release() override
    {
        LONG count = InterlockedDecrement(&m_ref);
        if (count == 0)
            delete this;
        return static_cast<ULONG>(count);
    }

    STDMETHODIMP CreateInstance(IUnknown* outer, REFIID riid, void** ppvObject) override
    {
        if (ppvObject == nullptr)
            return E_POINTER;
        *ppvObject = nullptr;
        if (outer != nullptr)
            return CLASS_E_NOAGGREGATION;

        CShellCommand* command = new (std::nothrow) CShellCommand();
        if (command == nullptr)
            return E_OUTOFMEMORY;
        HRESULT hr = command->QueryInterface(riid, ppvObject);
        command->Release();
        return hr;
    }

    STDMETHODIMP LockServer(BOOL lock) override
    {
        if (lock)
            InterlockedIncrement(&g_cRef);
        else
            InterlockedDecrement(&g_cRef);
        return S_OK;
    }

private:
    LONG m_ref = 1;
};

STDAPI DllGetClassObject(REFCLSID rclsid, REFIID riid, void** ppvObject)
{
    if (ppvObject == nullptr)
        return E_POINTER;
    *ppvObject = nullptr;
    if (!IsEqualCLSID(rclsid, CLSID_HWShareCommand))
        return CLASS_E_CLASSNOTAVAILABLE;

    CClassFactory* factory = new (std::nothrow) CClassFactory();
    if (factory == nullptr)
        return E_OUTOFMEMORY;
    HRESULT hr = factory->QueryInterface(riid, ppvObject);
    factory->Release();
    return hr;
}

STDAPI DllCanUnloadNow()
{
    return g_cRef == 0 ? S_OK : S_FALSE;
}

BOOL WINAPI DllMain(HINSTANCE instance, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH)
    {
        g_hInstance = instance;
        DisableThreadLibraryCalls(instance);
    }
    else if (reason == DLL_PROCESS_DETACH)
    {
        g_hInstance = nullptr;
    }
    return TRUE;
}
