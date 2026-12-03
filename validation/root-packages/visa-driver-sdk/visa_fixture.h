#ifndef INSTRUMENT_VISA_FIXTURE_H
#define INSTRUMENT_VISA_FIXTURE_H
/* VPP-4.3 fixed-width ABI, checked against visa-sys0.2.0 visa.h. Test-only. */
#include <stdint.h>
#ifdef _WIN32
#define VISA_CALL __stdcall
#else
#define VISA_CALL
#endif
typedef uint32_t ViUInt32, ViSession, ViObject, ViFindList, ViJobId, ViAttr,
    ViAccessMode, ViEventType, ViEvent, ViEventFilter;
typedef uint16_t ViUInt16;
typedef int16_t ViInt16;
typedef int32_t ViStatus;
typedef uintptr_t ViAttrState;
typedef char ViChar;
typedef void *ViAddr;
typedef const char *ViConstString, *ViConstRsrc, *ViConstKeyId;
typedef uint8_t *ViPBuf;
typedef const uint8_t *ViConstBuf;
typedef ViUInt32 *ViPUInt32;
typedef ViSession *ViPSession;
typedef ViFindList *ViPFindList;
typedef ViJobId *ViPJobId;
typedef ViUInt16 *ViPUInt16;
typedef ViEventType *ViPEventType;
typedef ViEvent *ViPEvent;
typedef ViStatus (VISA_CALL *ViHndlr)(ViSession, ViEventType, ViEvent, ViAddr);
typedef char ViSession_must_be_32_bits[sizeof(ViSession)==4?1:-1];
typedef char ViStatus_must_be_32_bits[sizeof(ViStatus)==4?1:-1];
ViStatus VISA_CALL viOpenDefaultRM(ViPSession vi);
ViStatus VISA_CALL viOpen(ViSession sesn, ViConstRsrc name, ViAccessMode mode, ViUInt32 timeout, ViPSession vi);
ViStatus VISA_CALL viClose(ViObject vi);
ViStatus VISA_CALL viGetAttribute(ViObject vi, ViAttr attrName, void *attrValue);
ViStatus VISA_CALL viSetAttribute(ViObject vi, ViAttr attrName, ViAttrState attrValue);
ViStatus VISA_CALL viWrite(ViSession vi, ViConstBuf buf, ViUInt32 cnt, ViPUInt32 retCnt);
ViStatus VISA_CALL viRead(ViSession vi, ViPBuf buf, ViUInt32 cnt, ViPUInt32 retCnt);
ViStatus VISA_CALL viReadSTB(ViSession vi, ViPUInt16 status);
ViStatus VISA_CALL viClear(ViSession vi);
ViStatus VISA_CALL viGpibSendIFC(ViSession vi);
ViStatus VISA_CALL viStatusDesc(ViObject vi, ViStatus status, ViChar desc[]);
ViStatus VISA_CALL viAssertIntrSignal(ViSession vi, ViInt16 mode, ViUInt32 statusID);
ViStatus VISA_CALL viAssertTrigger(ViSession vi, ViUInt16 protocol);
ViStatus VISA_CALL viAssertUtilSignal(ViSession vi, ViUInt16 line);
ViStatus VISA_CALL viBufRead(ViSession vi, ViPBuf buf, ViUInt32 cnt, ViPUInt32 retCnt);
ViStatus VISA_CALL viBufWrite(ViSession vi, ViConstBuf buf, ViUInt32 cnt, ViPUInt32 retCnt);
ViStatus VISA_CALL viDisableEvent(ViSession vi, ViEventType eventType, ViUInt16 mechanism);
ViStatus VISA_CALL viDiscardEvents(ViSession vi, ViEventType eventType, ViUInt16 mechanism);
ViStatus VISA_CALL viEnableEvent(ViSession vi, ViEventType eventType, ViUInt16 mechanism, ViEventFilter context);
ViStatus VISA_CALL viFindNext(ViFindList vi, ViChar desc[]);
ViStatus VISA_CALL viFindRsrc(ViSession sesn, ViConstString expr, ViPFindList vi, ViPUInt32 retCnt, ViChar desc[]);
ViStatus VISA_CALL viFlush(ViSession vi, ViUInt16 mask);
ViStatus VISA_CALL viGpibCommand(ViSession vi, ViConstBuf cmd, ViUInt32 cnt, ViPUInt32 retCnt);
ViStatus VISA_CALL viGpibControlATN(ViSession vi, ViUInt16 mode);
ViStatus VISA_CALL viGpibControlREN(ViSession vi, ViUInt16 mode);
ViStatus VISA_CALL viInstallHandler(ViSession vi, ViEventType eventType, ViHndlr handler, ViAddr userHandle);
ViStatus VISA_CALL viLock(ViSession vi, ViAccessMode lockType, ViUInt32 timeout, ViConstKeyId requestedKey, ViChar accessKey[]);
ViStatus VISA_CALL viParseRsrc(ViSession rmSesn, ViConstRsrc rsrcName, ViPUInt16 intfType, ViPUInt16 intfNum);
ViStatus VISA_CALL viReadAsync(ViSession vi, ViPBuf buf, ViUInt32 cnt, ViPJobId jobId);
ViStatus VISA_CALL viSetBuf(ViSession vi, ViUInt16 mask, ViUInt32 size);
ViStatus VISA_CALL viTerminate(ViObject vi, ViUInt16 degree, ViJobId jobId);
ViStatus VISA_CALL viUninstallHandler(ViSession vi, ViEventType eventType, ViHndlr handler, ViAddr userHandle);
ViStatus VISA_CALL viUnlock(ViSession vi);
ViStatus VISA_CALL viWaitOnEvent(ViSession vi, ViEventType inEventType, ViUInt32 timeout, ViPEventType outEventType, ViPEvent outContext);
ViStatus VISA_CALL viWriteAsync(ViSession vi, ViConstBuf buf, ViUInt32 cnt, ViPJobId jobId);
#endif
