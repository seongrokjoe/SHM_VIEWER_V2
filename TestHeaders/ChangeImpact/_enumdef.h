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

// 다른 멤버의 합을 값으로 쓰는 enum (MAX_A를 지우면 MAX_UNIT 식도 함께 고쳐야 함)
enum eMAX_UNIT
{
    MAX_A = 10,
    MAX_B = 2,
    MAX_C = 1,
    MAX_D = 20,
    MAX_UNIT = (MAX_A + MAX_B + MAX_C + MAX_D)
};

#endif
