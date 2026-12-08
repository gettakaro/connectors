class CfgPatches {
    class takaro_server {
        name = "Takaro server connector";
        author = "Takaro";
        url = "https://takaro.io";
        requiredVersion = 2.18;
        requiredAddons[] = {};
        units[] = {};
        weapons[] = {};
    };
};

class CfgFunctions {
    class takaro {
        tag = "takaro";
        class server {
            file = "\takaro_server\functions";
            class preStart { preStart = 1; };
            class preInit { preInit = 1; };
            class tick {};
            class request {};
            class give {};
            class killed {};
            class weaponName {};
            class watchDamage {};
            class hookChat {};
            class places {};
            class survey {};
        };
    };
};
