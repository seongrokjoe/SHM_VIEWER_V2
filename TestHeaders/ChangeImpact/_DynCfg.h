// Change Impact 탭 체험용 예제 헤더 (실제 SCTC 헤더가 아님)
typedef struct tagDynCfg
{
    int         sizetagDynCfg;
    eRunState   state;
    double      speed[MAX_TMC];
    char        name[32];
} tagDynCfg;
