/* Hardware-free VISA ABI fixture. Only this private proof links these symbols.
 * VPP-4.3: ViSession/ViAttr=u32, ViStatus=i32, ViBoolean=u16,
 * ViAttrState is pointer-sized. Never load this as an installed VISA provider. */
#include <stdint.h>
#include <string.h>
static uint32_t override_attr;static uint16_t override_value;
static int mode,offset,closes,clears,ifcs,close_fail,ifc_fail,rm_closed,policy;
void shim_reset(void){override_attr=0;override_value=0;mode=offset=closes=clears=ifcs=close_fail=ifc_fail=rm_closed=policy=0;}
void shim_attr(uint32_t attr,uint16_t value){override_attr=attr;override_value=value;}
void shim_reply(int value){mode=value;offset=0;}
void shim_fail(int close_value,int ifc_value){close_fail=close_value;ifc_fail=ifc_value;}
int shim_count(int which){return which==0?closes:which==1?clears:which==2?ifcs:which==3?rm_closed:policy;}
int32_t viOpenDefaultRM(uint32_t *result){*result=1;return 0;}
int32_t viOpen(uint32_t rm,const char *name,uint32_t access,uint32_t timeout,uint32_t *result){(void)rm;(void)access;(void)timeout;*result=strstr(name,"INTFC")?3:2;return 0;}
int32_t viClose(uint32_t session){if(session==1){rm_closed++;return 0;}closes++;if(close_fail){close_fail=0;return -1073807360;}return 0;}
int32_t viGetAttribute(uint32_t session,uint32_t attr,void *result){
 if(attr==3221159937u){strcpy((char*)result,override_attr==attr?(session==3?"INSTR":"INTFC"):session==3?"INTFC":"INSTR");return 0;}
 uint16_t value=attr==1073676657u?1:attr==1073676662u?2:attr==1073676658u?7:attr==1073676659u?4:attr==1073676392u?1:0;
 if(attr==override_attr)value=override_value;*(uint16_t*)result=value;return 0;
}
int32_t viSetAttribute(uint32_t session,uint32_t attr,uintptr_t value){(void)session;if(attr==1073676310u&&value==1)policy|=1;if(attr==1073676342u&&value==0)policy|=2;if(attr==1073676344u&&value==0)policy|=4;return 0;}
int32_t viWrite(uint32_t session,const uint8_t *bytes,uint32_t length,uint32_t *written){(void)session;(void)bytes;*written=length;return rm_closed?-1073807360:0;}
int32_t viRead(uint32_t session,uint8_t *bytes,uint32_t length,uint32_t *actual){
 (void)session;if(mode==3){bytes[0]=1;*actual=1;return 1073676294;}
 if(mode==4){bytes[0]=1;*actual=1;return 1073676293;}
 if(mode==1||mode==2){const char *text=mode==1?"42\n":"42";*actual=(uint32_t)strlen(text);memcpy(bytes,text,*actual);return 0;}
 uint32_t count=(uint32_t)(4098-offset);if(count>length)count=length;
 for(uint32_t i=0;i<count;i++){int index=offset+(int)i;bytes[i]=index<4096?(uint8_t)(index%256):index==4096?13:10;}
 offset+=(int)count;*actual=count;return offset==4098?0:1073676294;
}
int32_t viReadSTB(uint32_t session,uint16_t *status){(void)session;*status=mode==5?256:13;return 0;}
int32_t viClear(uint32_t session){(void)session;clears++;return 0;}
int32_t viGpibSendIFC(uint32_t session){(void)session;ifcs++;return ifc_fail?-1073807339:0;}
int32_t viStatusDesc(uint32_t session,int32_t status,char *description){(void)session;(void)status;strcpy(description,"injected VISA test status");return 0;}
