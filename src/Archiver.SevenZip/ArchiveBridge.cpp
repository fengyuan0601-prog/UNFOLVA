// SPDX-License-Identifier: LGPL-2.1-or-later
// A streaming adapter for the unmodified, separately replaceable 7-Zip DLL.
#define INITGUID
#include <windows.h>
#include <oleauto.h>
#include <new>
#include <atomic>
#include "7zip/Archive/IArchive.h"
#include "7zip/IPassword.h"

using ReadFn = HRESULT(WINAPI *)(int, void *, UInt32, UInt32 *);
using SeekFn = HRESULT(WINAPI *)(int, Int64, UInt32, UInt64 *);
using VolumeFn = HRESULT(WINAPI *)(const wchar_t *, int *);
using PasswordFn = HRESULT(WINAPI *)(BSTR *);
using ProgressFn = HRESULT(WINAPI *)();
using BeginFn = HRESULT(WINAPI *)(UInt32, int *);
using WriteFn = HRESULT(WINAPI *)(const void *, UInt32);
using FinishFn = HRESULT(WINAPI *)(Int32);
using CreateFn = HRESULT(WINAPI *)(const GUID *, const GUID *, void **);

struct Input
{
    ReadFn read;
    SeekFn seek;
    VolumeFn volume;
    PasswordFn password;
    ProgressFn progress;
};

class Source final : public IInStream
{
    std::atomic<ULONG> refs{1};
    Input input;
    int index;
public:
    Source(Input callbacks, int stream) : input(callbacks), index(stream) {}
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID id, void **value) noexcept override
    {
        *value = nullptr;
        if (id == IID_IUnknown || id == IID_ISequentialInStream || id == IID_IInStream)
            *value = static_cast<IInStream *>(this);
        if (!*value) return E_NOINTERFACE;
        AddRef();
        return S_OK;
    }
    ULONG STDMETHODCALLTYPE AddRef() noexcept override { return ++refs; }
    ULONG STDMETHODCALLTYPE Release() noexcept override
    {
        auto remaining = --refs;
        if (!remaining) delete this;
        return remaining;
    }
    HRESULT STDMETHODCALLTYPE Read(void *data, UInt32 size, UInt32 *count) noexcept override
    {
        UInt32 ignored;
        return input.read(index, data, size, count ? count : &ignored);
    }
    HRESULT STDMETHODCALLTYPE Seek(Int64 offset, UInt32 origin, UInt64 *position) noexcept override
    {
        UInt64 ignored;
        return input.seek(index, offset, origin, position ? position : &ignored);
    }
};

class OpenCallbacks final : public IArchiveOpenCallback, public IArchiveOpenVolumeCallback, public ICryptoGetTextPassword
{
    std::atomic<ULONG> refs{1};
    Input input;
    BSTR name;
public:
    OpenCallbacks(Input callbacks, const wchar_t *fileName) : input(callbacks), name(SysAllocString(fileName)) {}
    ~OpenCallbacks() { SysFreeString(name); }
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID id, void **value) noexcept override
    {
        *value = nullptr;
        if (id == IID_IUnknown || id == IID_IArchiveOpenCallback)
            *value = static_cast<IArchiveOpenCallback *>(this);
        else if (id == IID_IArchiveOpenVolumeCallback)
            *value = static_cast<IArchiveOpenVolumeCallback *>(this);
        else if (id == IID_ICryptoGetTextPassword)
            *value = static_cast<ICryptoGetTextPassword *>(this);
        if (!*value) return E_NOINTERFACE;
        AddRef();
        return S_OK;
    }
    ULONG STDMETHODCALLTYPE AddRef() noexcept override { return ++refs; }
    ULONG STDMETHODCALLTYPE Release() noexcept override
    {
        auto remaining = --refs;
        if (!remaining) delete this;
        return remaining;
    }
    HRESULT STDMETHODCALLTYPE SetTotal(const UInt64 *, const UInt64 *) noexcept override { return input.progress(); }
    HRESULT STDMETHODCALLTYPE SetCompleted(const UInt64 *, const UInt64 *) noexcept override { return input.progress(); }
    HRESULT STDMETHODCALLTYPE CryptoGetTextPassword(BSTR *password) noexcept override { return input.password(password); }
    HRESULT STDMETHODCALLTYPE GetProperty(PROPID property, PROPVARIANT *value) noexcept override
    {
        PropVariantClear(value);
        if (property == kpidName)
        {
            if (!name) return E_OUTOFMEMORY;
            value->bstrVal = SysAllocString(name);
            if (!value->bstrVal) return E_OUTOFMEMORY;
            value->vt = VT_BSTR;
        }
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE GetStream(const wchar_t *nameRequested, IInStream **stream) noexcept override
    {
        *stream = nullptr;
        int index = -1;
        HRESULT result = input.volume(nameRequested, &index);
        if (result != S_OK) return result;
        *stream = new (std::nothrow) Source(input, index);
        return *stream ? S_OK : E_OUTOFMEMORY;
    }
};

class Sink final : public ISequentialOutStream
{
    std::atomic<ULONG> refs{1};
    WriteFn write;
public:
    explicit Sink(WriteFn callback) : write(callback) {}
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID id, void **value) noexcept override
    {
        *value = nullptr;
        if (id == IID_IUnknown || id == IID_ISequentialOutStream)
            *value = static_cast<ISequentialOutStream *>(this);
        if (!*value) return E_NOINTERFACE;
        AddRef();
        return S_OK;
    }
    ULONG STDMETHODCALLTYPE AddRef() noexcept override { return ++refs; }
    ULONG STDMETHODCALLTYPE Release() noexcept override
    {
        auto remaining = --refs;
        if (!remaining) delete this;
        return remaining;
    }
    HRESULT STDMETHODCALLTYPE Write(const void *data, UInt32 size, UInt32 *processed) noexcept override
    {
        HRESULT result = write(data, size);
        if (processed) *processed = result == S_OK ? size : 0;
        return result;
    }
};

class ExtractCallbacks final : public IArchiveExtractCallback, public IArchiveExtractCallbackMessage2, public ICryptoGetTextPassword
{
    std::atomic<ULONG> refs{1};
    Input input;
    BeginFn begin;
    WriteFn write;
    FinishFn finish;
    bool active = false;
public:
    ExtractCallbacks(Input callbacks, BeginFn onBegin, WriteFn onWrite, FinishFn onFinish)
        : input(callbacks), begin(onBegin), write(onWrite), finish(onFinish) {}
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID id, void **value) noexcept override
    {
        *value = nullptr;
        if (id == IID_IUnknown || id == IID_IProgress || id == IID_IArchiveExtractCallback)
            *value = static_cast<IArchiveExtractCallback *>(this);
        else if (id == IID_IArchiveExtractCallbackMessage2)
            *value = static_cast<IArchiveExtractCallbackMessage2 *>(this);
        else if (id == IID_ICryptoGetTextPassword)
            *value = static_cast<ICryptoGetTextPassword *>(this);
        if (!*value) return E_NOINTERFACE;
        AddRef();
        return S_OK;
    }
    ULONG STDMETHODCALLTYPE AddRef() noexcept override { return ++refs; }
    ULONG STDMETHODCALLTYPE Release() noexcept override
    {
        auto remaining = --refs;
        if (!remaining) delete this;
        return remaining;
    }
    HRESULT STDMETHODCALLTYPE SetTotal(UInt64) noexcept override { return input.progress(); }
    HRESULT STDMETHODCALLTYPE SetCompleted(const UInt64 *) noexcept override { return input.progress(); }
    HRESULT STDMETHODCALLTYPE CryptoGetTextPassword(BSTR *password) noexcept override { return input.password(password); }
    HRESULT STDMETHODCALLTYPE GetStream(UInt32 index, ISequentialOutStream **stream, Int32 mode) noexcept override
    {
        using namespace NArchive::NExtract;
        *stream = nullptr;
        active = false;
        if (mode != NAskMode::kExtract) return input.progress();
        int wanted = 0;
        HRESULT result = begin(index, &wanted);
        if (result != S_OK || !wanted) return result;
        *stream = new (std::nothrow) Sink(write);
        if (!*stream) return E_OUTOFMEMORY;
        active = true;
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE PrepareOperation(Int32) noexcept override { return input.progress(); }
    HRESULT STDMETHODCALLTYPE SetOperationResult(Int32 result) noexcept override
    {
        if (!active) return result == 0 ? S_OK : finish(result);
        active = false;
        return finish(result);
    }
    HRESULT STDMETHODCALLTYPE ReportExtractResult(UInt32, UInt32, Int32 result) noexcept override
    {
        return result == 0 ? S_OK : finish(result);
    }
};

struct Session
{
    HMODULE engine = nullptr;
    IInArchive *archive = nullptr;
    Input input;
    ~Session()
    {
        if (archive) { archive->Close(); archive->Release(); }
        if (engine) FreeLibrary(engine);
    }
};

struct Item
{
    BSTR path;
    Int64 size;
    Int64 packed;
    Int64 modified;
    UInt32 flags;
    UInt32 crc;
};

struct Property : PROPVARIANT
{
    Property() : PROPVARIANT{} {}
    ~Property() { PropVariantClear(this); }
    bool IsTrue() const { return vt == VT_BOOL && boolVal != VARIANT_FALSE; }
    UInt32 Word() const { return vt == VT_UI4 ? ulVal : 0; }
    Int64 Size() const { return vt == VT_UI8 && uhVal.QuadPart <= INT64_MAX ? static_cast<Int64>(uhVal.QuadPart) : -1; }
    bool HasText() const { return vt == VT_BSTR && SysStringLen(bstrVal) != 0; }
};

extern "C" __declspec(dllexport) HRESULT WINAPI OpenArchive(const wchar_t *engine, const wchar_t *name, BYTE type,
    UInt32 codePage, const Input *input, Session **session)
{
    *session = nullptr;
    auto state = new (std::nothrow) Session{};
    if (!state) return E_OUTOFMEMORY;
    state->input = *input;
    auto load = [&]() -> HRESULT
    {
        state->engine = LoadLibraryExW(engine, nullptr, LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
        if (!state->engine) return HRESULT_FROM_WIN32(GetLastError());
        auto create = reinterpret_cast<CreateFn>(GetProcAddress(state->engine, "CreateObject"));
        if (!create) return E_NOTIMPL;
        const GUID format = {0x23170f69, 0x40c1, 0x278a, {0x10, 0, 0, 1, 0x10, type, 0, 0}};
        HRESULT result = create(&format, &IID_IInArchive, reinterpret_cast<void **>(&state->archive));
        if (result != S_OK) return result;
        if (type == 1 && codePage)
        {
            ISetProperties *properties = nullptr;
            result = state->archive->QueryInterface(IID_ISetProperties, reinterpret_cast<void **>(&properties));
            if (result != S_OK) return result;
            const wchar_t *property = L"cp";
            Property value;
            value.vt = VT_UI4;
            value.ulVal = codePage;
            result = properties->SetProperties(&property, &value, 1);
            properties->Release();
            if (result != S_OK) return result;
        }
        auto source = new (std::nothrow) Source(*input, 0);
        auto callbacks = new (std::nothrow) OpenCallbacks(*input, name);
        if (!source || !callbacks) result = E_OUTOFMEMORY;
        else
        {
            const UInt64 scan = 0;
            result = state->archive->Open(source, &scan, callbacks);
        }
        if (source) source->Release();
        if (callbacks) callbacks->Release();
        return result;
    };
    HRESULT result = load();
    if (result != S_OK) delete state;
    else *session = state;
    return result;
}

extern "C" __declspec(dllexport) void WINAPI CloseArchive(Session *session) { delete session; }

extern "C" __declspec(dllexport) HRESULT WINAPI GetArchiveInfo(Session *session, UInt32 *count, int *solid)
{
    Property value;
    HRESULT result = session->archive->GetArchiveProperty(kpidErrorFlags, &value);
    if (FAILED(result)) return result;
    if (value.Word() != 0) return HRESULT_FROM_WIN32(ERROR_FILE_CORRUPT);
    PropVariantClear(&value);
    result = session->archive->GetArchiveProperty(kpidSolid, &value);
    if (FAILED(result)) return result;
    *solid = value.IsTrue() ? 1 : 0;
    return session->archive->GetNumberOfItems(count);
}

extern "C" __declspec(dllexport) HRESULT WINAPI GetArchiveItem(Session *session, UInt32 index, Item *item)
{
    *item = {};
    Property path, size, packed, modified, directory, encrypted, attrib, mode, symlink, hardlink, copy, alt, crc;
    const PROPID ids[] = {kpidPath, kpidSize, kpidPackSize, kpidMTime, kpidIsDir, kpidEncrypted, kpidAttrib,
        kpidPosixAttrib, kpidSymLink, kpidHardLink, kpidCopyLink, kpidIsAltStream, kpidCRC};
    Property *values[] = {&path, &size, &packed, &modified, &directory, &encrypted, &attrib,
        &mode, &symlink, &hardlink, &copy, &alt, &crc};
    for (size_t i = 0; i < sizeof(ids) / sizeof(ids[0]); ++i)
    {
        HRESULT result = session->archive->GetProperty(index, ids[i], values[i]);
        if (FAILED(result)) return result;
    }
    item->size = size.Size();
    item->packed = packed.Size();
    item->modified = modified.vt == VT_FILETIME
        ? (static_cast<Int64>(modified.filetime.dwHighDateTime) << 32) | modified.filetime.dwLowDateTime : 0;
    item->flags = (directory.IsTrue() ? 1u : 0u) | (encrypted.IsTrue() ? 2u : 0u);
    const UInt32 posix = mode.Word() ? mode.Word() : attrib.Word() >> 16;
    const UInt32 fileType = posix & 0xf000;
    if (symlink.HasText() || hardlink.HasText() || copy.HasText() || alt.IsTrue() ||
        (attrib.Word() & FILE_ATTRIBUTE_REPARSE_POINT) ||
        (fileType && fileType != 0x4000 && fileType != 0x8000))
        item->flags |= 4;
    if (crc.vt == VT_UI4) { item->crc = crc.ulVal; item->flags |= 8; }
    if (path.vt == VT_BSTR) { item->path = path.bstrVal; path.vt = VT_EMPTY; }
    return S_OK;
}

extern "C" __declspec(dllexport) HRESULT WINAPI ExtractItems(Session *session, const UInt32 *indices, UInt32 count,
    BeginFn begin, WriteFn write, FinishFn finish)
{
    auto callbacks = new (std::nothrow) ExtractCallbacks(session->input, begin, write, finish);
    if (!callbacks) return E_OUTOFMEMORY;
    HRESULT result = session->archive->Extract(indices, count, 0, callbacks);
    callbacks->Release();
    return result;
}
