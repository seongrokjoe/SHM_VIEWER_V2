// Change Impact 탭 체험용 예제 헤더 (실제 SCTC 헤더가 아님)
#ifndef _ENUMDEF_H
#define _ENUMDEF_H

#define MODULE_COUNT    10                      // 모듈 수
#define MAX_TMC         (MODULE_COUNT * 2)      // MODULE_COUNT를 따라 바뀜
#define MAX_RECIPE      32
const int MAX_PATHS = 12;

enum eTask_ID
{
    eTI_IDLE = 0,
    eTI_LOAD,
    eTI_UNLOAD,
    eTI_PICK,
    eTI_PLACE,
    eTI_ALIGN,
    eTI_EOT             // 항상 마지막
};

typedef enum _eRunState
{
    eRS_STOP,
    eRS_RUN,
    eRS_PAUSE,
    eRS_ERROR = 100
} eRunState;

#endif
