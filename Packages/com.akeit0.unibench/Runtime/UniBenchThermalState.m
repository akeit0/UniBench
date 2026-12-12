#import <Foundation/Foundation.h>

int UniBenchGetThermalState(void)
{
    return (int)NSProcessInfo.processInfo.thermalState;
}
