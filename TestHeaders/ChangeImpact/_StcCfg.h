// Change Impact 탭 체험용 예제 헤더 (실제 SCTC 헤더가 아님)
typedef struct tagPathConf
{
    int     enable;
    double  offset[3];
} tagPathConf;

typedef struct tagStcCfg
{
    int         sizetagStcCfg;
    int         moduleType[MODULE_COUNT];
    tagPathConf path[MAX_PATHS];
    char        spare[64];
} tagStcCfg;
