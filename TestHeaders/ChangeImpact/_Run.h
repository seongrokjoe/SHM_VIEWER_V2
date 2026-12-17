// Change Impact 탭 체험용 예제 헤더 (실제 SCTC 헤더가 아님)
typedef struct tagLogInfo
{
    int     code;
    char    text[12];
} tagLogInfo;

typedef struct tagTMCInfo
{
    int     id;
    int     stConf[MAX_PATHS];
} tagTMCInfo;

typedef struct tagTaskInfo
{
    eTask_ID    task;
    int         state;
} tagTaskInfo;

typedef struct tagRun
{
    int         sizetagRun;
    tagLogInfo  stLog[MODULE_COUNT];
    tagTMCInfo  stTMC[4];
    tagTaskInfo stTask[eTI_EOT];
    long        lTmc[MAX_TMC];
    int         unitState[MAX_UNIT];
    eTask_ID    curTask;
    eRunState   runState;
    int         tail;
} tagRun;
