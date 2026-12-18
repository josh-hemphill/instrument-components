/* Hardware-free VISA ABI fixture. Only this private proof links these symbols.
 * VPP-4.3: ViSession/ViAttr=u32, ViStatus=i32, ViBoolean=u16,
 * ViAttrState is pointer-sized. Never load this as an installed VISA provider. */
#include "visa_fixture.h"
#include <string.h>
#include <stdlib.h>

/* Session transport cases. Model an inherited LF terminator, no send END and
 * completion before viReadAsync returns. The driver proof keeps the original
 * paths, including aborts for unexpected async calls. */
static int transport, termchar, send_end;
static ViHndlr completion;
static ViAddr completion_context;
static ViUInt32 received;
static ViEventType completion_type;
static int transfers, terminations;
int shim_transfers(void) { return transfers; }
int shim_terminations(void) { return terminations; }
void shim_complete_read(void) {
    if (!completion || completion(2, completion_type, 9, completion_context) < 0) abort();
}
static ViJobId job;
void shim_transport(int active) {
    if (completion) abort();
    transfers = terminations = 0;
    transport = active;
    termchar = 1;
    send_end = 0;
}
int shim_framing(void) { return termchar | (send_end << 1); }

static uint32_t override_attr;static uint16_t override_value;
static int mode,offset,closes,clears,ifcs,close_fail,ifc_fail,rm_closed,policy;
void shim_reset(void){override_attr=0;override_value=0;mode=offset=closes=clears=ifcs=close_fail=ifc_fail=rm_closed=policy=0;}
void shim_attr(uint32_t attr,uint16_t value){override_attr=attr;override_value=value;}
void shim_reply(int value){mode=value;offset=0;}
void shim_fail(int close_value,int ifc_value){close_fail=close_value;ifc_fail=ifc_value;}
int shim_count(int which){return which==0?closes:which==1?clears:which==2?ifcs:which==3?rm_closed:policy;}
int32_t VISA_CALL viOpenDefaultRM(uint32_t *result){*result=1;return 0;}
int32_t VISA_CALL viOpen(uint32_t rm,const char *name,uint32_t access,uint32_t timeout,uint32_t *result){(void)rm;(void)access;(void)timeout;*result=strstr(name,"INTFC")?3:2;return 0;}
int32_t VISA_CALL viClose(uint32_t session){if(session==1){rm_closed++;return 0;}closes++;if(close_fail){close_fail=0;return -1073807360;}return 0;}
int32_t VISA_CALL viGetAttribute(uint32_t session,uint32_t attr,void *result){
 if (transport && attr == 1073676344u) { *(ViUInt16*)result = termchar; return 0; }
 if (transport && attr == 1073676310u) { *(ViUInt16*)result = send_end; return 0; }
 if(transport && session == 9) {
    switch(attr) {
    case 0x3FFF4025: *(ViStatus*)result = mode == 14 ? -1073807339 : 0; break;
    case 0x3FFF4006: *(ViJobId*)result = job; break;
    case 0x3FFF4026: *(ViUInt32*)result = received; break;
    case 0x3FFF4028: *(uint64_t*)result = received; break;
    default: abort();
    }
    return 0;
 }
 if(attr==3221159937u){strcpy((char*)result,override_attr==attr?(session==3?"INSTR":"INTFC"):session==3?"INTFC":"INSTR");return 0;}
 uint16_t value=attr==1073676657u?1:attr==1073676662u?2:attr==1073676658u?7:attr==1073676659u?4:attr==1073676392u?1:0;
 if(attr==override_attr)value=override_value;*(uint16_t*)result=value;return 0;
}
int32_t VISA_CALL viSetAttribute(uint32_t session,uint32_t attr,uintptr_t value){(void)session;
 if (transport) {
    /* VI_WARN_NSUP_ATTR_STATE. A setter can complete without applying the value. */
    if ((mode == 9 && attr == 1073676344u && !value) ||
        (mode == 10 && attr == 1073676310u && value)) return 0x3FFF0084;
    if (attr==1073676344u) termchar = (int)value;
    if (attr==1073676310u) {
        if (mode == 8) return -1073807360;
        send_end = (int)value;
    }
 }
 if(attr==1073676310u&&value==1)policy|=1;if(attr==1073676342u&&value==0)policy|=2;if(attr==1073676344u&&value==0)policy|=4;return 0;}
int32_t VISA_CALL viWrite(uint32_t session,const uint8_t *bytes,uint32_t length,uint32_t *written){(void)session;
 if (transport && (!bytes || length != 3 || bytes[0]!=1 || bytes[1]!=10 || bytes[2]!=2)) abort();
 transfers++;
 if (transport && mode==13) return -1073807339;
 *written=length;return rm_closed?-1073807360:0;}
int32_t VISA_CALL viRead(uint32_t session,uint8_t *bytes,uint32_t length,uint32_t *actual){
 (void)session;
 if (transport) {
    transfers++;
    if (mode == 13) return -1073807339;
    const uint8_t frame[] = {1, 10, 2, 0, 255};
    *actual = termchar ? 2 : sizeof(frame);
    if (length < *actual) abort();
    memcpy(bytes, frame, *actual);
    return 0;
 }
 if(mode==3){bytes[0]=1;*actual=1;return 1073676294;}
 if(mode==4){bytes[0]=1;*actual=1;return 1073676293;}
 if(mode==1||mode==2){const char *text=mode==1?"42\n":"42";*actual=(uint32_t)strlen(text);memcpy(bytes,text,*actual);return 0;}
 uint32_t count=(uint32_t)(4098-offset);if(count>length)count=length;
 for(uint32_t i=0;i<count;i++){int index=offset+(int)i;bytes[i]=index<4096?(uint8_t)(index%256):index==4096?13:10;}
 offset+=(int)count;*actual=count;return offset==4098?0:1073676294;
}
int32_t VISA_CALL viReadSTB(uint32_t session,uint16_t *status){(void)session;*status=mode==5?256:13;return 0;}
int32_t VISA_CALL viClear(uint32_t session){(void)session;clears++;return mode==6 ? -1073807339 : mode==7 ? -1073807360 : 0;}
int32_t VISA_CALL viGpibSendIFC(uint32_t session){(void)session;ifcs++;return ifc_fail?-1073807339:0;}
int32_t VISA_CALL viStatusDesc(uint32_t session,int32_t status,char *description){(void)session;(void)status;strcpy(description,"injected VISA test status");return 0;}

/* MSVC retains SDK-unused functions in upstream codegen objects. Resolving
 * their symbols is not simulated support: any accidental call aborts the proof. */
#include <stdlib.h>
ViStatus VISA_CALL viAssertIntrSignal(ViSession vi, ViInt16 mode, ViUInt32 statusID) { abort(); }
ViStatus VISA_CALL viAssertTrigger(ViSession vi, ViUInt16 protocol) { abort(); }
ViStatus VISA_CALL viAssertUtilSignal(ViSession vi, ViUInt16 line) { abort(); }
ViStatus VISA_CALL viBufRead(ViSession vi, ViPBuf buf, ViUInt32 cnt, ViPUInt32 retCnt) { abort(); }
ViStatus VISA_CALL viBufWrite(ViSession vi, ViConstBuf buf, ViUInt32 cnt, ViPUInt32 retCnt) { abort(); }
ViStatus VISA_CALL viDisableEvent(ViSession vi, ViEventType eventType, ViUInt16 mechanism) {
    if (!transport || eventType != completion_type) abort();
    return 0;
}
ViStatus VISA_CALL viDiscardEvents(ViSession vi, ViEventType eventType, ViUInt16 mechanism) { abort(); }
ViStatus VISA_CALL viEnableEvent(ViSession vi, ViEventType eventType, ViUInt16 mechanism, ViEventFilter context) {
    if (!completion || eventType != completion_type) abort();
    return 0;
}
ViStatus VISA_CALL viFindNext(ViFindList vi, ViChar desc[]) { abort(); }
ViStatus VISA_CALL viFindRsrc(ViSession sesn, ViConstString expr, ViPFindList vi, ViPUInt32 retCnt, ViChar desc[]) { abort(); }
ViStatus VISA_CALL viFlush(ViSession vi, ViUInt16 mask) { abort(); }
ViStatus VISA_CALL viGpibCommand(ViSession vi, ViConstBuf cmd, ViUInt32 cnt, ViPUInt32 retCnt) { abort(); }
ViStatus VISA_CALL viGpibControlATN(ViSession vi, ViUInt16 mode) { abort(); }
ViStatus VISA_CALL viGpibControlREN(ViSession vi, ViUInt16 mode) { abort(); }
ViStatus VISA_CALL viInstallHandler(ViSession vi, ViEventType eventType, ViHndlr handler, ViAddr userHandle) {
    if (!transport || completion || !handler) abort();
    if (mode == 12) return -1073807360;
    completion = handler;
    completion_context = userHandle;
    completion_type = eventType;
    return 0;
}
ViStatus VISA_CALL viLock(ViSession vi, ViAccessMode lockType, ViUInt32 timeout, ViConstKeyId requestedKey, ViChar accessKey[]) { abort(); }
ViStatus VISA_CALL viParseRsrc(ViSession rmSesn, ViConstRsrc rsrcName, ViPUInt16 intfType, ViPUInt16 intfNum) { abort(); }
ViStatus VISA_CALL viReadAsync(ViSession vi, ViPBuf buf, ViUInt32 cnt, ViPJobId jobId) {
    if (!completion) abort();
    *jobId = ++job;
    ViStatus status = viRead(vi, buf, cnt, &received);
    if (status < 0) return status;
    if (mode == 11) return 0;
    return completion(vi, completion_type, 9, completion_context);
}
ViStatus VISA_CALL viSetBuf(ViSession vi, ViUInt16 mask, ViUInt32 size) { abort(); }
ViStatus VISA_CALL viTerminate(ViObject vi, ViUInt16 degree, ViJobId jobId) {
    if (!transport || mode != 11) abort();
    terminations++;
    return 0;
}
ViStatus VISA_CALL viUninstallHandler(ViSession vi, ViEventType eventType, ViHndlr handler, ViAddr userHandle) {
    if (!completion || completion != handler || completion_context != userHandle) abort();
    completion = NULL;
    completion_context = NULL;
    return 0;
}
ViStatus VISA_CALL viUnlock(ViSession vi) { abort(); }
ViStatus VISA_CALL viWaitOnEvent(ViSession vi, ViEventType inEventType, ViUInt32 timeout, ViPEventType outEventType, ViPEvent outContext) { abort(); }
ViStatus VISA_CALL viWriteAsync(ViSession vi, ViConstBuf buf, ViUInt32 cnt, ViPJobId jobId) {
    if (!completion) abort();
    *jobId = ++job;
    ViStatus status = viWrite(vi, buf, cnt, &received);
    if (status < 0) return status;
    return completion(vi, completion_type, 9, completion_context);
}
