module TcHmi.Functions.HMI {
    // import { notReal } from './commented-out';
    export function Unregistered(value: number): string {
        return value.toFixed(1);
    }
}
TcHmi.Functions.registerFunctionEx('Unregistered', 'TcHmi.Functions.HMI', TcHmi.Functions.HMI.Unregistered);